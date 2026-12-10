import type { ReactNode } from 'react'
import { act, renderHook, waitFor } from '@testing-library/react'
import type { RenderHookResult } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/http'
import { useCameraMedia } from './useCameraMedia'
import type { CameraMedia, CameraTransportFailure } from './useCameraMedia'
import { fakeClockDeadline } from '../../../test/settle'

const DEVICE = '11111111-2222-3333-4444-555555555555'
const SNAPSHOT = `/api/devices/${DEVICE}/camera/snapshot`
const MSE = `/api/devices/${DEVICE}/camera/stream.mp4`
const SOCKET = `/api/devices/${DEVICE}/camera/stream.ws`
const WEBRTC = `/api/devices/${DEVICE}/camera/webrtc.ws`

const RECOVERY_BACKOFF_STEPS = 4

const PAST_THE_LAST_BACKOFF_MS = 40_000

const RECOVERY_WINDOW_MS = 10_000

const FLAP_WINDOW_MS = 20_000

function wrapper({ children }: { children: ReactNode }) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return <QueryClientProvider client={client}>{children}</QueryClientProvider>
}

let probeSignals: AbortSignal[] = []

let probes: { url: string; method: string }[] = []

function record(url: string, init?: RequestInit) {
  probes.push({ url, method: init?.method ?? 'GET' })
  if (init?.signal) probeSignals.push(init.signal)
}

function stubProbe(status: number) {
  return vi.fn((url: string, init?: RequestInit) => {
    record(url, init)
    return Promise.resolve(new Response(null, { status }))
  })
}

function stubRoutes(statuses: Record<string, number>) {
  return vi.fn((url: string, init?: RequestInit) => {
    record(url, init)
    return Promise.resolve(new Response(null, { status: statuses[url] ?? 404 }))
  })
}

beforeEach(() => {
  probeSignals = []
  probes = []
})

afterEach(() => {
  vi.useRealTimers()
  vi.restoreAllMocks()
})

async function arrangeHealthyStream() {
  vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue({
    snapshot: SNAPSHOT, mse: MSE, socket: SOCKET, maxViewers: 3,
  })
  vi.stubGlobal('fetch', stubProbe(200))

  const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper })
  await waitFor(() => expect(result.current.kind).toBe('stream'))
  return result
}

async function advance(ms: number) {
  await act(async () => {
    await vi.advanceTimersByTimeAsync(ms)
  })
}

async function flapOnce(result: RenderHookResult<CameraMedia, unknown>['result']) {
  const started = Date.now()
  result.current.onMediaError()
  await waitFor(() => expect(result.current.kind).toBe('unavailable'))
  while (result.current.kind !== 'stream') {
    if (Date.now() - started > FLAP_WINDOW_MS) throw new Error('the stream was not offered again')
    await act(async () => {
      await vi.advanceTimersToNextTimerAsync()
    })
  }
  return Date.now() - started
}

async function failAndSettle(
  result: RenderHookResult<CameraMedia, unknown>['result'],
  reason?: CameraTransportFailure,
) {
  vi.useFakeTimers()
  try {
    await act(async () => {
      result.current.onMediaError(reason)
      await vi.advanceTimersByTimeAsync(PAST_THE_LAST_BACKOFF_MS)
    })
  } finally {
    vi.useRealTimers()
  }
}

describe('useCameraMedia', () => {
  it('plays the stream when the device offers one', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue({
      snapshot: SNAPSHOT, mse: MSE, socket: SOCKET, maxViewers: 3,
    })

    const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper })

    await waitFor(() => expect(result.current.kind).toBe('stream'))
    expect(result.current.socketUrl).toBe(SOCKET)
    expect(result.current.streamUrl).toBe(MSE)
    expect(result.current.snapshotUrl).toBe(SNAPSHOT)
    expect(result.current.notice).toBeNull()
  })

  it('falls back to snapshots when the device offers no stream', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue({
      snapshot: SNAPSHOT, mse: null, socket: null, maxViewers: 3,
    })

    const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper })

    await waitFor(() => expect(result.current.kind).toBe('snapshot'))
    expect(result.current.streamUrl).toBeNull()
  })

  it('reports unavailable when stream-info itself fails', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockRejectedValue(new Error('503'))

    const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper })

    await waitFor(() => expect(result.current.kind).toBe('unavailable'))
    expect(result.current.streamUrl).toBeNull()
    expect(result.current.snapshotUrl).toBeNull()
  })

  it('says the plane is missing rather than blaming a camera that is not broken', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockRejectedValue(
      new ApiError('unavailable', 503, 'MediaPlaneNotConfigured'),
    )

    const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper })

    await waitFor(() => expect(result.current.kind).toBe('unavailable'))
    expect(result.current.notice).toContain('media plane')
  })

  it('says the transports were switched off rather than that the plane is missing', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockRejectedValue(
      new ApiError('unavailable', 503, 'MediaPlaneTransportDisabled'),
    )

    const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper })

    await waitFor(() => expect(result.current.kind).toBe('unavailable'))
    expect(result.current.notice).toContain('switched its transports off')
  })

  it('keeps the plain notice for an unexplained failure', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockRejectedValue(new ApiError('unavailable', 503))

    const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper })

    await waitFor(() => expect(result.current.kind).toBe('unavailable'))
    expect(result.current.notice).not.toContain('media plane')
  })

  it('says who is watching when the media error turns out to be the viewer limit', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue({
      snapshot: SNAPSHOT, mse: MSE, socket: SOCKET, maxViewers: 3,
    })
    vi.stubGlobal('fetch', stubProbe(429))

    const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper })
    await waitFor(() => expect(result.current.kind).toBe('stream'))
    result.current.onMediaError()

    await waitFor(() => expect(result.current.kind).toBe('snapshot'))
    expect(result.current.notice).toMatch(/watching/i)
    expect(result.current.snapshotUrl).toBe(SNAPSHOT)
  })

  it('reports unavailable when the media error turns out to be a missing workload', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue({
      snapshot: SNAPSHOT, mse: MSE, socket: SOCKET, maxViewers: 3,
    })
    vi.stubGlobal('fetch', stubProbe(503))

    const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper })
    await waitFor(() => expect(result.current.kind).toBe('stream'))
    result.current.onMediaError()

    await waitFor(() => expect(result.current.kind).toBe('unavailable'))
    expect(result.current.notice).toMatch(/not available/i)
  })

  it('diagnoses a failure without opening a stream', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue({
      snapshot: SNAPSHOT, mse: MSE, socket: SOCKET, maxViewers: 3,
    })
    vi.stubGlobal('fetch', stubProbe(200))

    const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper })
    await waitFor(() => expect(result.current.kind).toBe('stream'))
    result.current.onMediaError()

    await waitFor(() => expect(probes[0]).toEqual({ url: MSE, method: 'HEAD' }))
    await waitFor(() => expect(result.current.kind).toBe('stream'))
    expect(probes.filter((probe) => probe.url === MSE && probe.method === 'GET')).toHaveLength(0)
  })

  it('asks the snapshot whether the camera is alive before rebuilding', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue({
      snapshot: SNAPSHOT, mse: MSE, socket: SOCKET, maxViewers: 3,
    })
    vi.stubGlobal('fetch', stubRoutes({ [MSE]: 200, [SNAPSHOT]: 503 }))

    const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper })
    await waitFor(() => expect(result.current.kind).toBe('stream'))
    result.current.onMediaError()

    await waitFor(() => expect(result.current.kind).toBe('unavailable'))
    expect(result.current.notice).toMatch(/not available/i)
    expect(probes.slice(0, 2)).toEqual([
      { url: MSE, method: 'HEAD' },
      { url: SNAPSHOT, method: 'GET' },
    ])
  })

  it('recovers on its own once the camera comes back', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue({
      snapshot: SNAPSHOT, mse: MSE, socket: SOCKET, maxViewers: 3,
    })
    let status = 503
    vi.stubGlobal('fetch', vi.fn((_url: string, init?: RequestInit) => {
      if (init?.signal) probeSignals.push(init.signal)
      return Promise.resolve(new Response(null, { status }))
    }))

    const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper })
    await waitFor(() => expect(result.current.kind).toBe('stream'))
    result.current.onMediaError()
    await waitFor(() => expect(result.current.kind).toBe('unavailable'))

    status = 200

    await advance(RECOVERY_WINDOW_MS)
    expect(result.current.kind).toBe('stream')
    expect(result.current.notice).toBeNull()
  })

  it('comes back live after the network of the viewer drops and the probe cannot even be sent', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue({
      snapshot: SNAPSHOT, mse: MSE, socket: SOCKET, maxViewers: 3,
    })
    let online = false
    vi.stubGlobal('fetch', vi.fn((url: string, init?: RequestInit) => {
      record(url, init)
      return online
        ? Promise.resolve(new Response(null, { status: 200 }))
        : Promise.reject(new TypeError('Failed to fetch'))
    }))

    const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper })
    await waitFor(() => expect(result.current.kind).toBe('stream'))
    result.current.onMediaError()
    await waitFor(() => expect(result.current.kind).toBe('unavailable'))
    expect(result.current.notice).not.toMatch(/not available/i)

    await advance(RECOVERY_WINDOW_MS)
    expect(result.current.kind).toBe('unavailable')

    online = true
    await advance(PAST_THE_LAST_BACKOFF_MS)
    expect(result.current.kind).toBe('stream')
    expect(result.current.notice).toBeNull()
  })

  it('gives up on a probe the network swallows and comes back once the camera answers again', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue({
      snapshot: SNAPSHOT, mse: MSE, socket: SOCKET, maxViewers: 3,
    })
    let blackHoled = true
    vi.stubGlobal('fetch', vi.fn((url: string, init?: RequestInit) => {
      record(url, init)
      if (!blackHoled) return Promise.resolve(new Response(null, { status: 200 }))
      return new Promise<Response>((_resolve, reject) => {
        init?.signal?.addEventListener('abort', () => reject(new DOMException('timed out', 'TimeoutError')))
      })
    }))

    const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper })
    await waitFor(() => expect(result.current.kind).toBe('stream'))
    result.current.onMediaError()
    expect(probes[0]).toEqual({ url: MSE, method: 'HEAD' })

    await advance(PAST_THE_LAST_BACKOFF_MS)
    expect(result.current.kind).toBe('unavailable')

    blackHoled = false
    await advance(PAST_THE_LAST_BACKOFF_MS)
    expect(result.current.kind).toBe('stream')
  })

  it('does not spend a viewer slot to find out whether the camera is back', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue({
      snapshot: SNAPSHOT, mse: MSE, socket: SOCKET, maxViewers: 3,
    })
    const urls: string[] = []
    vi.stubGlobal('fetch', vi.fn((url: string, init?: RequestInit) => {
      urls.push(url)
      record(url, init)
      return Promise.resolve(new Response(null, { status: 503 }))
    }))

    const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper })
    await waitFor(() => expect(result.current.kind).toBe('stream'))
    result.current.onMediaError()
    await waitFor(() => expect(result.current.kind).toBe('unavailable'))

    await advance(RECOVERY_WINDOW_MS)
    expect(urls.length).toBeGreaterThan(1)
    expect(urls[0]).toBe(MSE)
    expect(urls.slice(1).every((u) => u === SNAPSHOT)).toBe(true)
  })

  it('recovers a stream-only camera by asking the stream', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue({
      snapshot: null, mse: MSE, socket: SOCKET, maxViewers: 3,
    })
    let status = 503
    const urls: string[] = []
    vi.stubGlobal('fetch', vi.fn((url: string, init?: RequestInit) => {
      urls.push(url)
      record(url, init)
      return Promise.resolve(new Response(null, { status }))
    }))

    const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper })
    await waitFor(() => expect(result.current.kind).toBe('stream'))
    result.current.onMediaError()
    await waitFor(() => expect(result.current.kind).toBe('unavailable'))

    status = 200
    await advance(RECOVERY_WINDOW_MS)
    expect(result.current.kind).toBe('stream')
    expect(urls.every((u) => u === MSE)).toBe(true)
    expect(probes.filter((probe) => probe.url === MSE).some((probe) => probe.method === 'GET'))
      .toBe(true)
  })

  it('rebuilds the transport when it dies while the camera is fine', async () => {
    const result = await arrangeHealthyStream()
    const before = result.current.streamGeneration

    await failAndSettle(result)

    expect(result.current.streamGeneration).toBeGreaterThan(before)
    expect(result.current.kind).toBe('stream')
  })

  it('stops rebuilding the transport and falls back once the escalation is spent', async () => {
    const result = await arrangeHealthyStream()

    for (let attempt = 0; attempt <= RECOVERY_BACKOFF_STEPS; attempt++) {
      await failAndSettle(result)
    }

    expect(result.current.kind).toBe('snapshot')
    expect(result.current.notice).toBe('Live video is not working here, so this is showing still images.')
  })

  it('recovers from the viewer limit once a slot comes free', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue({
      snapshot: SNAPSHOT, mse: MSE, socket: SOCKET, maxViewers: 3,
    })
    let status = 429
    vi.stubGlobal('fetch', vi.fn((_url: string, init?: RequestInit) => {
      if (init?.signal) probeSignals.push(init.signal)
      return Promise.resolve(new Response(null, { status }))
    }))

    const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper })
    await waitFor(() => expect(result.current.kind).toBe('stream'))
    result.current.onMediaError()
    await waitFor(() => expect(result.current.kind).toBe('snapshot'))

    status = 200

    await advance(RECOVERY_WINDOW_MS)
    expect(result.current.kind).toBe('stream')
    expect(result.current.notice).toBeNull()
  })

  it('asks the stream, not the snapshot, while at the viewer limit', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue({
      snapshot: SNAPSHOT, mse: MSE, socket: SOCKET, maxViewers: 3,
    })
    const urls: string[] = []
    vi.stubGlobal('fetch', vi.fn((url: string, init?: RequestInit) => {
      urls.push(url)
      record(url, init)
      return Promise.resolve(new Response(null, { status: url === SNAPSHOT ? 200 : 429 }))
    }))

    const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper })
    await waitFor(() => expect(result.current.kind).toBe('stream'))
    result.current.onMediaError()
    await waitFor(() => expect(result.current.kind).toBe('snapshot'))

    await advance(RECOVERY_WINDOW_MS)
    expect(urls.length).toBeGreaterThan(1)
    expect(urls.every((u) => u === MSE)).toBe(true)
    expect(probes.every((probe) => probe.method === 'HEAD')).toBe(true)
  })

  it('retries stream-info after it fails', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    const spy = vi.spyOn(apiClient.devices, 'getCameraStreamInfo')
      .mockRejectedValueOnce(new Error('503'))
      .mockResolvedValue({ snapshot: SNAPSHOT, mse: MSE, socket: SOCKET, maxViewers: 3 })

    const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper })
    await waitFor(() => expect(result.current.kind).toBe('unavailable'))

    await advance(RECOVERY_WINDOW_MS)
    expect(result.current.kind).toBe('stream')
    expect(spy.mock.calls.length).toBeGreaterThan(1)
  })

  it('re-asks a failed stream-info for a tile far less often than for a panel', async () => {
    vi.useFakeTimers()
    try {
      const spy = vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockRejectedValue(new Error('503'))

      renderHook(() => useCameraMedia(DEVICE, { stillsOnly: true }), { wrapper })
      await act(async () => {
        await vi.advanceTimersByTimeAsync(30_000)
      })
      expect(spy).toHaveBeenCalledTimes(1)

      await act(async () => {
        await vi.advanceTimersByTimeAsync(31_000)
      })
      expect(spy).toHaveBeenCalledTimes(2)
    } finally {
      vi.useRealTimers()
    }
  })

  it('does not restart the backoff while the camera keeps flapping', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue({
      snapshot: SNAPSHOT, mse: MSE, socket: SOCKET, maxViewers: 3,
    })
    vi.stubGlobal('fetch', vi.fn((url: string) =>
      Promise.resolve(new Response(null, { status: url === SNAPSHOT ? 200 : 503 }))))

    const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper })
    await waitFor(() => expect(result.current.kind).toBe('stream'))

    const gaps: number[] = []
    for (let i = 0; i < 3; i += 1) {
      gaps.push(await flapOnce(result))
    }

    expect(gaps[1]).toBeGreaterThan(gaps[0])
    expect(gaps[2]).toBeGreaterThan(gaps[1])
  })

  it('forgets the backoff once the camera actually plays', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue({
      snapshot: SNAPSHOT, mse: MSE, socket: SOCKET, maxViewers: 3,
    })
    vi.stubGlobal('fetch', vi.fn((url: string) =>
      Promise.resolve(new Response(null, { status: url === SNAPSHOT ? 200 : 503 }))))

    const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper })
    await waitFor(() => expect(result.current.kind).toBe('stream'))

    const first = await flapOnce(result)
    await flapOnce(result)
    result.current.onMediaPlaying()
    const afterPlaying = await flapOnce(result)

    expect(afterPlaying).toBeLessThan(first * 2)
  })

  describe('a client that can never play', () => {
    const SIMULATED_WINDOW_MS = 60 * 60 * 1_000
    const DRIVE_STEP_MS = 1_000

    const ATTEMPT_CEILING = 12

    const FIRST_BACKOFF_STEP_MS = 2_000
    const COLD_RETRY_MS = 5 * 60 * 1_000

    function stubHealthyTransport() {
      const opened = { count: 0 }
      vi.stubGlobal('fetch', vi.fn((url: string, init?: RequestInit) => {
        if (url === MSE) opened.count += 1
        if (init?.signal) probeSignals.push(init.signal)
        return Promise.resolve(new Response(null, { status: 200 }))
      }))
      return opened
    }

    function failingPlayer(result: RenderHookResult<CameraMedia, unknown>['result']) {
      let mounted: number | null = null
      return async (windowMs: number) => {
        let mounts = 0
        const window = fakeClockDeadline(windowMs)
        for (let step = 0; ; step += 1) {
          if (step > 10_000) throw new Error(`no end of the ${windowMs} ms window after ${mounts} mounts`)
          if (result.current.kind !== 'stream') {
            mounted = null
          } else if (result.current.streamGeneration !== mounted) {
            mounted = result.current.streamGeneration
            mounts += 1
            await act(async () => {
              result.current.onMediaError()
            })
            continue
          }
          if (window.passed()) return mounts
          await act(async () => {
            await vi.advanceTimersToNextTimerAsync()
          })
        }
      }
    }

    async function arrangeUnplayableStream(snapshot: string | null) {
      vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue({
        snapshot, mse: MSE, socket: SOCKET, maxViewers: 3,
      })
      const opened = stubHealthyTransport()
      vi.useFakeTimers()
      const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper })
      await act(async () => {
        await vi.advanceTimersByTimeAsync(DRIVE_STEP_MS)
      })
      expect(result.current.kind).toBe('stream')
      return { result, opened, drive: failingPlayer(result) }
    }

    it('gives up on the transport rather than reconnecting for an hour', async () => {
      const { drive } = await arrangeUnplayableStream(SNAPSHOT)

      const early = await drive(SIMULATED_WINDOW_MS / 2)
      const late = await drive(SIMULATED_WINDOW_MS / 2)

      expect(early).toBeLessThanOrEqual(ATTEMPT_CEILING)
      expect(late).toBe(0)
    })

    it('stops probing the progressive route once it has given up', async () => {
      const { opened, drive } = await arrangeUnplayableStream(SNAPSHOT)

      await drive(SIMULATED_WINDOW_MS / 2)
      const spentEarly = opened.count
      await drive(SIMULATED_WINDOW_MS / 2)

      expect(spentEarly).toBeLessThanOrEqual(ATTEMPT_CEILING * 2)
      expect(opened.count).toBe(spentEarly)
    })

    it('settles on still images and says why', async () => {
      const { result, drive } = await arrangeUnplayableStream(SNAPSHOT)

      await drive(SIMULATED_WINDOW_MS / 2)

      expect(result.current.kind).toBe('snapshot')
      expect(result.current.snapshotUrl).toBe(SNAPSHOT)
      expect(result.current.notice).toMatch(/still/i)
    })

    it('gives up on a stream-only camera too', async () => {
      const { result, opened, drive } = await arrangeUnplayableStream(null)

      await drive(SIMULATED_WINDOW_MS / 2)
      const spentEarly = opened.count
      await drive(SIMULATED_WINDOW_MS / 2)

      expect(result.current.kind).toBe('unavailable')
      expect(opened.count).toBe(spentEarly)
    })

    it('keeps reconnecting a camera that does play between failures', async () => {
      const { result } = await arrangeUnplayableStream(SNAPSHOT)
      const episodes = ATTEMPT_CEILING * 3

      for (let episode = 0; episode < episodes; episode += 1) {
        await act(async () => {
          await vi.advanceTimersByTimeAsync(COLD_RETRY_MS)
        })
        expect(result.current.kind).toBe('stream')
        await act(async () => {
          result.current.onMediaPlaying()
          result.current.onMediaError()
        })
        await act(async () => {
          await vi.advanceTimersByTimeAsync(FIRST_BACKOFF_STEP_MS)
        })
      }

      expect(result.current.kind).toBe('stream')
    })

    it('does not re-diagnose on every dropped still frame', async () => {
      vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue({
        snapshot: SNAPSHOT, mse: MSE, socket: SOCKET, maxViewers: 3,
      })
      const opened = { count: 0 }
      vi.stubGlobal('fetch', vi.fn((url: string, init?: RequestInit) => {
        if (url === MSE) opened.count += 1
        if (init?.signal) probeSignals.push(init.signal)
        return Promise.resolve(new Response(null, { status: 429 }))
      }))
      vi.useFakeTimers()
      const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper })
      await act(async () => {
        await vi.advanceTimersByTimeAsync(DRIVE_STEP_MS)
      })
      expect(result.current.kind).toBe('stream')

      await act(async () => {
        result.current.onMediaError()
      })
      await act(async () => {
        await vi.advanceTimersByTimeAsync(DRIVE_STEP_MS)
      })
      expect(result.current.kind).toBe('snapshot')

      for (let elapsed = 0; elapsed < 5 * 60 * 1_000; elapsed += DRIVE_STEP_MS) {
        await act(async () => {
          await vi.advanceTimersByTimeAsync(DRIVE_STEP_MS)
          result.current.onMediaError()
        })
      }

      expect(opened.count).toBeLessThanOrEqual(40)
    })
  })

  it('settles at once when the player says the media is unplayable', async () => {
    const result = await arrangeHealthyStream()
    const before = result.current.streamGeneration

    await failAndSettle(result, 'unplayable')

    expect(result.current.kind).toBe('snapshot')
    expect(result.current.notice).toBe('Live video is not working here, so this is showing still images.')
    expect(result.current.streamGeneration).toBe(before)
    expect(probes).toEqual([])
  })

  it('keeps asking the camera when the failure is the transport rather than the media', async () => {
    const result = await arrangeHealthyStream()
    const before = result.current.streamGeneration

    await failAndSettle(result, 'transport')

    expect(result.current.kind).toBe('stream')
    expect(result.current.streamGeneration).toBeGreaterThan(before)
    expect(probes.some((probe) => probe.method === 'HEAD')).toBe(true)
  })

  it('stays on stills once it has settled, without a probe of any kind', async () => {
    const result = await arrangeHealthyStream()

    vi.useFakeTimers()
    try {
      await act(async () => {
        result.current.onMediaError('unplayable')
      })
      await act(async () => {
        await vi.advanceTimersByTimeAsync(PAST_THE_LAST_BACKOFF_MS * 10)
      })
    } finally {
      vi.useRealTimers()
    }

    expect(result.current.kind).toBe('snapshot')
    expect(probes).toEqual([])
  })
})

describe('useCameraMedia and the negotiated transport', () => {
  async function arrange(info: Record<string, unknown>) {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue(
      { maxViewers: 3, snapshot: null, mse: null, socket: null, ...info } as never,
    )
    vi.stubGlobal('fetch', stubProbe(200))

    const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper })
    await waitFor(() => expect(result.current.kind).not.toBe('loading'))
    return result
  }

  it('offers the negotiated transport when the host advertises one', async () => {
    const result = await arrange({ webRtc: WEBRTC, socket: SOCKET, mse: MSE, snapshot: SNAPSHOT })

    expect(result.current.kind).toBe('stream')
    expect(result.current.webRtcUrl).toBe(WEBRTC)
  })

  it('plays a camera that offers nothing but the negotiated transport', async () => {
    const result = await arrange({ webRtc: WEBRTC })

    expect(result.current.kind).toBe('stream')
    expect(result.current.socketUrl).toBeNull()
  })

  it('offers nothing to negotiate when the host advertises none', async () => {
    const result = await arrange({ socket: SOCKET, mse: MSE, snapshot: SNAPSHOT })

    expect(result.current.webRtcUrl).toBeNull()
    expect(result.current.socketUrl).toBe(SOCKET)
  })

  it('drops to the socket when the negotiation fails, and says nothing about it', async () => {
    const result = await arrange({ webRtc: WEBRTC, socket: SOCKET, mse: MSE, snapshot: SNAPSHOT })
    const before = result.current.streamGeneration

    await act(async () => {
      result.current.onWebRtcFailed()
    })

    expect(result.current.kind).toBe('stream')
    expect(result.current.webRtcUrl).toBeNull()
    expect(result.current.socketUrl).toBe(SOCKET)
    expect(result.current.notice).toBeNull()
    expect(result.current.streamGeneration).toBe(before)
    expect(probes).toEqual([])
  })

  it('tries the negotiation once more when its deadline simply passed', async () => {
    const result = await arrange({ webRtc: WEBRTC, socket: SOCKET, mse: MSE, snapshot: SNAPSHOT })
    const before = result.current.streamGeneration

    await act(async () => {
      result.current.onWebRtcFailed('silent')
    })

    expect(result.current.webRtcUrl).toBe(WEBRTC)
    expect(result.current.streamGeneration).toBe(before + 1)
  })

  it('gives the second attempt less of the window than the first', async () => {
    const result = await arrange({ webRtc: WEBRTC, socket: SOCKET, mse: MSE, snapshot: SNAPSHOT })
    const first = result.current.webRtcDeadlineMs

    await act(async () => {
      result.current.onWebRtcFailed('silent')
    })

    expect(result.current.webRtcDeadlineMs).toBeLessThan(first)
  })

  it('drops to the socket when the second attempt is silent too', async () => {
    const result = await arrange({ webRtc: WEBRTC, socket: SOCKET, mse: MSE, snapshot: SNAPSHOT })

    await act(async () => {
      result.current.onWebRtcFailed('silent')
    })
    await act(async () => {
      result.current.onWebRtcFailed('silent')
    })

    expect(result.current.webRtcUrl).toBeNull()
    expect(result.current.socketUrl).toBe(SOCKET)
  })

  it('spends no second attempt on a stated refusal', async () => {
    const result = await arrange({ webRtc: WEBRTC, socket: SOCKET, mse: MSE, snapshot: SNAPSHOT })
    const before = result.current.streamGeneration

    await act(async () => {
      result.current.onWebRtcFailed('stated')
    })

    expect(result.current.webRtcUrl).toBeNull()
    expect(result.current.streamGeneration).toBe(before)
  })

  const HELD_PICTURE_MS = 15_000

  async function playThenDrop(result: RenderHookResult<CameraMedia, unknown>['result'], heldMs = HELD_PICTURE_MS) {
    await act(async () => {
      result.current.onMediaPlaying()
    })
    await act(async () => {
      vi.advanceTimersByTime(heldMs)
    })
    await act(async () => {
      result.current.onWebRtcFailed('dropped')
    })
  }

  async function redialRefused(result: RenderHookResult<CameraMedia, unknown>['result'], times: number) {
    for (let refusal = 0; refusal < times; refusal++) {
      await act(async () => {
        vi.advanceTimersByTime(PAST_THE_LAST_BACKOFF_MS)
      })
      await act(async () => {
        result.current.onWebRtcFailed('stated')
      })
    }
  }

  async function arrangeOutageOnTheSocket() {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    const result = await arrange({ webRtc: WEBRTC, socket: SOCKET, mse: MSE, snapshot: SNAPSHOT })
    await playThenDrop(result)
    await redialRefused(result, RECOVERY_BACKOFF_STEPS)
    await act(async () => {
      vi.advanceTimersByTime(PAST_THE_LAST_BACKOFF_MS)
    })
    expect(result.current.webRtcUrl).toBeNull()
    expect(result.current.socketUrl).toBe(SOCKET)
    return result
  }

  it('redials the negotiation, after a pause, when a stream that played drops', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    const result = await arrange({ webRtc: WEBRTC, socket: SOCKET, mse: MSE, snapshot: SNAPSHOT })
    const before = result.current.streamGeneration

    await playThenDrop(result)
    const atOnce = result.current.streamGeneration
    await act(async () => {
      vi.advanceTimersByTime(PAST_THE_LAST_BACKOFF_MS)
    })

    expect(atOnce).toBe(before)
    expect(result.current.webRtcUrl).toBe(WEBRTC)
    expect(result.current.streamGeneration).toBe(before + 1)
    expect(probes).toEqual([])
  })

  it('keeps redialling, never at once, while the camera refuses after a drop', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    const result = await arrange({ webRtc: WEBRTC, socket: SOCKET, mse: MSE, snapshot: SNAPSHOT })
    await playThenDrop(result)

    await redialRefused(result, RECOVERY_BACKOFF_STEPS - 1)
    const refusedAt = result.current.streamGeneration
    await act(async () => {
      vi.advanceTimersByTime(1_000)
    })

    expect(result.current.webRtcUrl).toBe(WEBRTC)
    expect(result.current.streamGeneration).toBe(refusedAt)
  })

  it('starts the redials over once one of them holds a picture', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    const result = await arrange({ webRtc: WEBRTC, socket: SOCKET, mse: MSE, snapshot: SNAPSHOT })
    await playThenDrop(result)
    await redialRefused(result, RECOVERY_BACKOFF_STEPS - 1)

    await playThenDrop(result)
    await redialRefused(result, RECOVERY_BACKOFF_STEPS - 1)

    expect(result.current.webRtcUrl).toBe(WEBRTC)
  })

  it('settles on the socket for good when the pair only ever flaps', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    const result = await arrange({ webRtc: WEBRTC, socket: SOCKET, mse: MSE, snapshot: SNAPSHOT })

    for (let flap = 0; flap <= RECOVERY_BACKOFF_STEPS; flap++) {
      await playThenDrop(result, 1_000)
      await act(async () => {
        vi.advanceTimersByTime(PAST_THE_LAST_BACKOFF_MS)
      })
    }
    await act(async () => {
      result.current.onMediaPlaying()
    })

    expect(result.current.webRtcUrl).toBeNull()
    expect(result.current.socketUrl).toBe(SOCKET)
  })

  it('counts the hold from the first picture, not from a resume after a stall', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    const result = await arrange({ webRtc: WEBRTC, socket: SOCKET, mse: MSE, snapshot: SNAPSHOT })
    await act(async () => {
      result.current.onMediaPlaying()
    })
    await act(async () => {
      vi.advanceTimersByTime(5 * 60_000)
    })

    await playThenDrop(result, 3_000)
    await redialRefused(result, RECOVERY_BACKOFF_STEPS)
    await act(async () => {
      vi.advanceTimersByTime(PAST_THE_LAST_BACKOFF_MS)
    })
    await act(async () => {
      result.current.onMediaError('transport')
    })
    await act(async () => {
      vi.advanceTimersByTime(PAST_THE_LAST_BACKOFF_MS)
    })

    expect(result.current.webRtcUrl).toBe(WEBRTC)
  })

  it('drops to the socket once the redials after a drop are spent', async () => {
    const result = await arrangeOutageOnTheSocket()

    expect(result.current.notice).toBeNull()
  })

  it('returns to the negotiation once the socket plays after the redials ran out', async () => {
    const result = await arrangeOutageOnTheSocket()

    await act(async () => {
      result.current.onMediaPlaying()
    })

    expect(result.current.webRtcUrl).toBe(WEBRTC)
  })

  it('keeps the socket when the negotiation it handed back fails without playing', async () => {
    const result = await arrangeOutageOnTheSocket()
    await act(async () => {
      result.current.onMediaPlaying()
    })

    await act(async () => {
      result.current.onWebRtcFailed('stated')
    })
    await act(async () => {
      result.current.onMediaPlaying()
    })

    expect(result.current.webRtcUrl).toBeNull()
    expect(result.current.socketUrl).toBe(SOCKET)
  })

  it('keeps the socket when the negotiation it handed back only flaps', async () => {
    const result = await arrangeOutageOnTheSocket()
    await act(async () => {
      result.current.onMediaPlaying()
    })

    for (let flap = 0; flap <= RECOVERY_BACKOFF_STEPS; flap++) {
      await playThenDrop(result, 1_000)
      await act(async () => {
        vi.advanceTimersByTime(PAST_THE_LAST_BACKOFF_MS)
      })
    }
    await act(async () => {
      result.current.onMediaPlaying()
    })

    expect(result.current.webRtcUrl).toBeNull()
    expect(result.current.socketUrl).toBe(SOCKET)
  })

  it('hands the camera back to the pair when the socket below it fails too', async () => {
    const result = await arrangeOutageOnTheSocket()

    await act(async () => {
      result.current.onMediaError('transport')
    })
    await act(async () => {
      vi.advanceTimersByTime(PAST_THE_LAST_BACKOFF_MS)
    })

    expect(result.current.kind).toBe('stream')
    expect(result.current.webRtcUrl).toBe(WEBRTC)
  })

  it('goes back to the pair rather than settling when the socket below it cannot play the media', async () => {
    const result = await arrangeOutageOnTheSocket()

    await act(async () => {
      result.current.onMediaError('unplayable')
    })
    await act(async () => {
      vi.advanceTimersByTime(PAST_THE_LAST_BACKOFF_MS)
    })

    expect(result.current.kind).toBe('stream')
    expect(result.current.webRtcUrl).toBe(WEBRTC)
  })

  it('rides out an hour-long outage at a bounded pace and comes back live on the pair', async () => {
    const result = await arrangeOutageOnTheSocket()
    let mounted: string | null = null
    let attempts = 0
    const failWhatever = async (camerasBack: boolean) => {
      if (result.current.kind !== 'stream') return false
      const rung = `${result.current.webRtcUrl ?? 'socket'}:${result.current.streamGeneration}`
      if (rung === mounted) return false
      mounted = rung
      attempts += 1
      await act(async () => {
        if (camerasBack) result.current.onMediaPlaying()
        else if (result.current.webRtcUrl) result.current.onWebRtcFailed('stated')
        else result.current.onMediaError('transport')
      })
      return true
    }

    for (let elapsed = 0; elapsed < 60 * 60 * 1_000; elapsed += 1_000) {
      await failWhatever(false)
      await act(async () => {
        vi.advanceTimersByTime(1_000)
      })
    }
    const inTheHour = attempts
    let back = false
    for (let elapsed = 0; !back && elapsed < 2 * 60 * 1_000; elapsed += 1_000) {
      back = await failWhatever(true)
      await act(async () => {
        vi.advanceTimersByTime(1_000)
      })
    }

    expect(inTheHour).toBeLessThanOrEqual(130)
    expect(back).toBe(true)
    expect(result.current.kind).toBe('stream')
    expect(result.current.webRtcUrl).toBe(WEBRTC)
  })

  it('cancels a pending redial when the picture comes back on its own', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    const result = await arrange({ webRtc: WEBRTC, socket: SOCKET, mse: MSE, snapshot: SNAPSHOT })
    await playThenDrop(result)
    const before = result.current.streamGeneration

    await act(async () => {
      result.current.onMediaPlaying()
    })
    await act(async () => {
      vi.advanceTimersByTime(PAST_THE_LAST_BACKOFF_MS)
    })

    expect(result.current.streamGeneration).toBe(before)
  })

  it('keeps redialling when the camera re-answers its other routes mid-outage', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const shared = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={client}>{children}</QueryClientProvider>
    )
    const answer = (snapshot: string) =>
      ({ webRtc: WEBRTC, socket: SOCKET, mse: MSE, snapshot, maxViewers: 3 }) as never
    const info = vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue(answer(SNAPSHOT))
    vi.stubGlobal('fetch', stubProbe(200))
    const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper: shared })
    await waitFor(() => expect(result.current.kind).not.toBe('loading'))
    await playThenDrop(result)

    info.mockResolvedValue(answer(`${SNAPSHOT}?token=fresh`))
    await act(async () => {
      await client.invalidateQueries()
    })
    await waitFor(() => expect(result.current.snapshotUrl).toBe(`${SNAPSHOT}?token=fresh`))
    const before = result.current.streamGeneration
    await redialRefused(result, 1)

    expect(result.current.streamGeneration).toBeGreaterThan(before)
    expect(result.current.webRtcUrl).toBe(WEBRTC)
  })

  it('retries a failed negotiation when there is nothing below it', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    const result = await arrange({ webRtc: WEBRTC })
    const before = result.current.streamGeneration

    await act(async () => {
      result.current.onWebRtcFailed()
    })
    await act(async () => {
      vi.advanceTimersByTime(PAST_THE_LAST_BACKOFF_MS)
    })

    expect(result.current.kind).toBe('stream')
    expect(result.current.webRtcUrl).toBe(WEBRTC)
    expect(result.current.streamGeneration).toBe(before + 1)
  })

  it('gives up on a camera that only negotiates once the retries are spent', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    const result = await arrange({ webRtc: WEBRTC })

    for (let attempt = 0; attempt <= RECOVERY_BACKOFF_STEPS; attempt++) {
      await act(async () => {
        result.current.onWebRtcFailed()
      })
      await act(async () => {
        vi.advanceTimersByTime(PAST_THE_LAST_BACKOFF_MS)
      })
    }

    expect(result.current.kind).toBe('unavailable')
  })

  it('settles on the stills of a camera that only negotiates', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    const result = await arrange({ webRtc: WEBRTC, snapshot: SNAPSHOT })
    vi.stubGlobal('fetch', stubProbe(503))

    for (let attempt = 0; attempt <= RECOVERY_BACKOFF_STEPS; attempt++) {
      await act(async () => {
        result.current.onWebRtcFailed()
      })
      await act(async () => {
        vi.advanceTimersByTime(PAST_THE_LAST_BACKOFF_MS)
      })
    }

    expect(result.current.kind).toBe('snapshot')
    expect(result.current.notice).toMatch(/still/i)
  })

  it('takes a camera that only negotiates back to the negotiation when it answers again', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    const result = await arrange({ webRtc: WEBRTC, snapshot: SNAPSHOT })

    for (let attempt = 0; attempt <= RECOVERY_BACKOFF_STEPS; attempt++) {
      await act(async () => {
        result.current.onWebRtcFailed()
      })
      await act(async () => {
        vi.advanceTimersByTime(PAST_THE_LAST_BACKOFF_MS)
      })
    }
    await act(async () => {
      vi.advanceTimersByTime(PAST_THE_LAST_BACKOFF_MS)
    })

    expect(probes.filter((probe) => probe.url === SNAPSHOT).map((probe) => probe.method)).toContain('GET')
    expect(result.current.kind).toBe('stream')
    expect(result.current.webRtcUrl).toBe(WEBRTC)
  })

  it('says stills are stills when there is nothing to probe', async () => {
    const result = await arrange({ webRtc: WEBRTC, socket: SOCKET, snapshot: SNAPSHOT })

    await act(async () => {
      result.current.onMediaError()
    })

    expect(result.current.kind).toBe('snapshot')
    expect(result.current.notice).toMatch(/still/i)
    expect(probes).toEqual([])
  })

  it('keeps a failed negotiation dropped when the camera changes its other routes', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const shared = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={client}>{children}</QueryClientProvider>
    )
    const answer = (snapshot: string) =>
      ({ webRtc: WEBRTC, socket: SOCKET, mse: MSE, snapshot, maxViewers: 3 }) as never
    const info = vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue(answer(SNAPSHOT))
    vi.stubGlobal('fetch', stubProbe(200))

    const { result } = renderHook(() => useCameraMedia(DEVICE), { wrapper: shared })
    await waitFor(() => expect(result.current.kind).not.toBe('loading'))
    await act(async () => {
      result.current.onWebRtcFailed()
    })
    info.mockResolvedValue(answer(`${SNAPSHOT}?token=fresh`))
    await act(async () => {
      await client.invalidateQueries()
    })
    await waitFor(() => expect(result.current.snapshotUrl).toBe(`${SNAPSHOT}?token=fresh`))

    expect(result.current.webRtcUrl).toBeNull()
  })
})

async function failStillAndSettle(result: RenderHookResult<CameraMedia, unknown>['result']) {
  vi.useFakeTimers()
  try {
    await act(async () => {
      result.current.onMediaError()
    })
    await act(async () => {
      await vi.advanceTimersByTimeAsync(PAST_THE_LAST_BACKOFF_MS)
    })
  } finally {
    vi.useRealTimers()
  }
}

describe('useCameraMedia in stills-only mode', () => {
  it('takes the still and none of the live rungs the camera offers', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue(
      { snapshot: SNAPSHOT, mse: MSE, socket: SOCKET, webRtc: WEBRTC, maxViewers: 3 } as never,
    )
    vi.stubGlobal('fetch', stubProbe(200))

    const { result } = renderHook(() => useCameraMedia(DEVICE, { stillsOnly: true }), { wrapper })

    await waitFor(() => expect(result.current.kind).toBe('snapshot'))
    expect(result.current.snapshotUrl).toBe(SNAPSHOT)
    expect(result.current.webRtcUrl).toBeNull()
    expect(result.current.socketUrl).toBeNull()
    expect(result.current.streamUrl).toBeNull()
  })

  it('names live-only as what it is when the camera publishes no still', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue(
      { snapshot: null, mse: null, socket: null, webRtc: WEBRTC, maxViewers: 3 } as never,
    )

    const { result } = renderHook(() => useCameraMedia(DEVICE, { stillsOnly: true }), { wrapper })

    await waitFor(() => expect(result.current.kind).toBe('unavailable'))
    expect(result.current.webRtcUrl).toBeNull()
    expect(result.current.notice).toBe('This camera has no still picture, only live video.')
  })

  it('does not offer live video on a camera that has none either', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue(
      { snapshot: null, mse: null, socket: null, webRtc: null, maxViewers: 3 } as never,
    )

    const { result } = renderHook(() => useCameraMedia(DEVICE, { stillsOnly: true }), { wrapper })

    await waitFor(() => expect(result.current.kind).toBe('unavailable'))
    expect(result.current.notice).toBe('This camera is not available right now.')
  })

  it('says only what it measured when the still fails, and probes the still to get back', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue({
      snapshot: SNAPSHOT, mse: MSE, socket: SOCKET, maxViewers: 3,
    })
    vi.stubGlobal('fetch', stubProbe(404))
    const { result } = renderHook(() => useCameraMedia(DEVICE, { stillsOnly: true }), { wrapper })
    await waitFor(() => expect(result.current.kind).toBe('snapshot'))

    await failStillAndSettle(result)

    expect(result.current.kind).toBe('unavailable')
    expect(result.current.notice).toBe('This camera did not send a picture.')
    expect(probes.length).toBeGreaterThan(0)
    expect(probes.every((probe) => probe.url === SNAPSHOT && probe.method === 'GET')).toBe(true)
  })

  it('paces the probe on the documented backoff and then drops to the slow lane', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue({
      snapshot: SNAPSHOT, mse: MSE, socket: SOCKET, maxViewers: 3,
    })
    vi.stubGlobal('fetch', stubProbe(404))
    const { result } = renderHook(() => useCameraMedia(DEVICE, { stillsOnly: true }), { wrapper })
    await waitFor(() => expect(result.current.kind).toBe('snapshot'))

    vi.useFakeTimers()
    try {
      await act(async () => {
        result.current.onMediaError()
      })
      const after = async (ms: number) => {
        await act(async () => {
          await vi.advanceTimersByTimeAsync(ms)
        })
        return probes.length
      }

      expect(await after(1_900)).toBe(0)
      expect(await after(200)).toBe(1)
      expect(await after(5_000)).toBe(2)
      expect(await after(15_000)).toBe(3)
      expect(await after(30_000)).toBe(4)
      expect(await after(60_000)).toBe(4)
      expect(await after(300_000)).toBe(5)
    } finally {
      vi.useRealTimers()
    }
  })

  it('starts the backoff over once a still has actually loaded', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue({
      snapshot: SNAPSHOT, mse: MSE, socket: SOCKET, maxViewers: 3,
    })
    vi.stubGlobal('fetch', stubProbe(200))
    const { result } = renderHook(() => useCameraMedia(DEVICE, { stillsOnly: true }), { wrapper })
    await waitFor(() => expect(result.current.kind).toBe('snapshot'))

    vi.useFakeTimers()
    try {
      await act(async () => {
        result.current.onMediaError()
      })
      await act(async () => {
        await vi.advanceTimersByTimeAsync(2_100)
      })
      expect(probes).toHaveLength(1)
      expect(result.current.kind).toBe('snapshot')

      await act(async () => {
        result.current.onStillLoaded()
      })
      await act(async () => {
        result.current.onMediaError()
      })
      await act(async () => {
        await vi.advanceTimersByTimeAsync(2_100)
      })

      expect(probes).toHaveLength(2)
    } finally {
      vi.useRealTimers()
    }
  })

  it('comes back on its own when the camera answers again', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue({
      snapshot: SNAPSHOT, mse: MSE, socket: SOCKET, maxViewers: 3,
    })
    vi.stubGlobal('fetch', stubProbe(200))
    const { result } = renderHook(() => useCameraMedia(DEVICE, { stillsOnly: true }), { wrapper })
    await waitFor(() => expect(result.current.kind).toBe('snapshot'))

    await failStillAndSettle(result)

    expect(result.current.kind).toBe('snapshot')
    expect(result.current.notice).toBeNull()
  })
})
