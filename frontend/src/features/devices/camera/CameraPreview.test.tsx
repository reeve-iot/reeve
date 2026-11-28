import { act, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { CameraPreview } from './CameraPreview'
import * as media from './useCameraMedia'
import type { CameraMedia } from './useCameraMedia'

const DEVICE = '11111111-2222-3333-4444-555555555555'

function stubMedia(overrides: Partial<CameraMedia>) {
  vi.spyOn(media, 'useCameraMedia').mockReturnValue({
    kind: 'loading',
    webRtcUrl: null,
    socketUrl: null,
    streamUrl: null,
    snapshotUrl: null,
    notice: null,
    maxViewers: null,
    webRtcDeadlineMs: 20_000,
    streamGeneration: 0,
    onMediaError: vi.fn(),
    onMediaPlaying: vi.fn(),
    onStillLoaded: vi.fn(),
    onWebRtcFailed: vi.fn(),
    ...overrides,
  })
}

afterEach(() => {
  vi.restoreAllMocks()
})

describe('CameraPreview', () => {
  it('negotiates with the camera when the host offers that transport', () => {
    stubMedia({ kind: 'stream', webRtcUrl: '/webrtc.ws', socketUrl: '/stream.ws', snapshotUrl: '/snap' })

    const { container } = render(<CameraPreview deviceId={DEVICE} label="C922" />)

    const video = container.querySelector('video')
    expect(video?.getAttribute('data-camera-webrtc')).toBe('/webrtc.ws')
    expect(video?.getAttribute('data-camera-socket')).toBeNull()
  })

  it('negotiates with a camera that has no proxied media at all', () => {
    stubMedia({ kind: 'stream', webRtcUrl: '/webrtc.ws', socketUrl: null, streamUrl: null, snapshotUrl: null })

    const { container } = render(<CameraPreview deviceId={DEVICE} label="C922" />)

    expect(container.querySelector('video')?.getAttribute('data-camera-webrtc')).toBe('/webrtc.ws')
  })

  it('plays a stream through the socket transport', () => {
    stubMedia({ kind: 'stream', socketUrl: '/stream.ws', streamUrl: '/stream.mp4', snapshotUrl: '/snap' })

    const { container } = render(<CameraPreview deviceId={DEVICE} label="C922" />)

    const video = container.querySelector('video')
    expect(video).not.toBeNull()
    expect(video?.getAttribute('data-camera-socket')).toBe('/stream.ws')
    expect(video?.getAttribute('src')).not.toBe('/stream.mp4')
    expect(video?.muted).toBe(true)
    expect(video?.hasAttribute('playsinline')).toBe(true)
  })

  it('plays a socket-only camera, with no progressive route to fall back on', () => {
    stubMedia({ kind: 'stream', socketUrl: '/stream.ws', streamUrl: null, snapshotUrl: null })

    const { container } = render(<CameraPreview deviceId={DEVICE} label="C922" />)

    expect(container.querySelector('video')?.getAttribute('data-camera-socket')).toBe('/stream.ws')
  })

  it('shows snapshots rather than a dead element when the host offers no socket', () => {
    stubMedia({ kind: 'stream', socketUrl: null, streamUrl: '/stream.mp4', snapshotUrl: '/snap' })

    const { container } = render(<CameraPreview deviceId={DEVICE} label="C922" />)

    expect(container.querySelector('video')).toBeNull()
    expect(screen.getByRole('img', { name: /C922/ }).getAttribute('src')).toContain('/snap')
  })

  it('polls a snapshot when there is no stream', () => {
    stubMedia({ kind: 'snapshot', snapshotUrl: '/snap' })

    render(<CameraPreview deviceId={DEVICE} label="C922" />)

    expect(screen.getByRole('img', { name: /C922/ }).getAttribute('src')).toContain('/snap')
  })

  it('says why rather than showing an empty frame when the viewer limit is hit', () => {
    stubMedia({ kind: 'snapshot', snapshotUrl: '/snap', notice: 'Too many people are watching this camera right now.' })

    render(<CameraPreview deviceId={DEVICE} label="C922" />)

    expect(screen.getByText(/too many people/i)).toBeInTheDocument()
  })

  it('says why rather than showing an empty frame when the camera is down', () => {
    stubMedia({ kind: 'unavailable', notice: 'This camera is not available right now.' })

    const { container } = render(<CameraPreview deviceId={DEVICE} label="C922" />)

    expect(screen.getByText(/not available/i)).toBeInTheDocument()
    expect(container.querySelector('video')).toBeNull()
    expect(container.querySelector('img')).toBeNull()
  })

  it('advances the snapshot cache-buster so a poll fetches a new frame', async () => {
    vi.useFakeTimers()
    try {
      stubMedia({ kind: 'snapshot', snapshotUrl: '/snap' })

      render(<CameraPreview deviceId={DEVICE} label="C922" refreshMs={1000} />)
      const first = screen.getByRole('img', { name: /C922/ }).getAttribute('src')
      await act(async () => {
        fireEvent.load(screen.getByRole('img', { name: /C922/ }))
      })

      await act(async () => {
        await vi.advanceTimersByTimeAsync(900)
      })
      expect(screen.getByRole('img', { name: /C922/ }).getAttribute('src')).toBe(first)

      await act(async () => {
        await vi.advanceTimersByTimeAsync(200)
      })

      expect(screen.getByRole('img', { name: /C922/ }).getAttribute('src')).not.toBe(first)
    } finally {
      vi.useRealTimers()
    }
  })

  it('leaves a slow frame alone instead of asking for the next one', async () => {
    vi.useFakeTimers()
    try {
      stubMedia({ kind: 'snapshot', snapshotUrl: '/snap' })

      render(<CameraPreview deviceId={DEVICE} label="C922" refreshMs={1000} />)
      const first = screen.getByRole('img', { name: /C922/ }).getAttribute('src')

      await act(async () => {
        await vi.advanceTimersByTimeAsync(5000)
      })
      expect(screen.getByRole('img', { name: /C922/ }).getAttribute('src')).toBe(first)

      await act(async () => {
        fireEvent.load(screen.getByRole('img', { name: /C922/ }))
        await vi.advanceTimersByTimeAsync(0)
      })

      expect(screen.getByRole('img', { name: /C922/ }).getAttribute('src')).not.toBe(first)
    } finally {
      vi.useRealTimers()
    }
  })

  it('keeps polling after a frame fails, so a camera that comes back is picked up', async () => {
    vi.useFakeTimers()
    try {
      stubMedia({ kind: 'snapshot', snapshotUrl: '/snap' })

      render(<CameraPreview deviceId={DEVICE} label="C922" refreshMs={1000} />)
      const first = screen.getByRole('img', { name: /C922/ }).getAttribute('src')

      await act(async () => {
        fireEvent.error(screen.getByRole('img', { name: /C922/ }))
        await vi.advanceTimersByTimeAsync(1100)
      })

      expect(screen.getByRole('img', { name: /C922/ }).getAttribute('src')).not.toBe(first)
    } finally {
      vi.useRealTimers()
    }
  })

  it('asks once and never again when the caller wants a still rather than a poll', async () => {
    vi.useFakeTimers()
    try {
      stubMedia({ kind: 'snapshot', snapshotUrl: '/snap' })

      render(<CameraPreview deviceId={DEVICE} label="C922" refreshMs={0} />)
      const first = screen.getByRole('img', { name: /C922/ }).getAttribute('src')

      await act(async () => {
        fireEvent.load(screen.getByRole('img', { name: /C922/ }))
        await vi.advanceTimersByTimeAsync(10_000)
      })

      expect(screen.getByRole('img', { name: /C922/ }).getAttribute('src')).toBe(first)
    } finally {
      vi.useRealTimers()
    }
  })

  it('shows the last still under a Connecting label until the live picture plays', () => {
    stubMedia({ kind: 'stream', webRtcUrl: '/webrtc.ws', socketUrl: null, snapshotUrl: '/snap' })

    const { container } = render(<CameraPreview deviceId={DEVICE} label="C922" />)

    expect(screen.getByTestId('camera-poster').getAttribute('src')).toBe('/snap')
    expect(screen.getByText('Connecting…')).toBeInTheDocument()

    fireEvent.playing(container.querySelector('video') as HTMLVideoElement)

    expect(screen.queryByTestId('camera-poster')).not.toBeInTheDocument()
    expect(screen.queryByText('Connecting…')).not.toBeInTheDocument()
  })

  it('shows the poster again when a live picture returns after a verdict without a new generation', () => {
    const live: Partial<CameraMedia> = { kind: 'stream', socketUrl: '/stream.ws', streamUrl: '/stream.mp4', snapshotUrl: '/snap' }
    const spy = vi.spyOn(media, 'useCameraMedia')
    stubMedia(live)
    const { container, rerender } = render(<CameraPreview deviceId={DEVICE} label="C922" />)
    fireEvent.playing(container.querySelector('video') as HTMLVideoElement)
    expect(screen.queryByTestId('camera-poster')).not.toBeInTheDocument()

    spy.mockRestore()
    stubMedia({ kind: 'unavailable', notice: 'The camera is not available right now.' })
    rerender(<CameraPreview deviceId={DEVICE} label="C922" />)
    expect(container.querySelector('video')).toBeNull()

    vi.restoreAllMocks()
    stubMedia(live)
    rerender(<CameraPreview deviceId={DEVICE} label="C922" />)

    expect(container.querySelector('video')).not.toBeNull()
    expect(screen.getByTestId('camera-poster').getAttribute('src')).toBe('/snap')
    expect(screen.getByText('Connecting…')).toBeInTheDocument()
  })

  it('shows the poster again when a redial replaces the element that played', () => {
    stubMedia({ kind: 'stream', socketUrl: '/stream.ws', snapshotUrl: '/snap', streamGeneration: 0 })
    const { container, rerender } = render(<CameraPreview deviceId={DEVICE} label="C922" />)
    fireEvent.playing(container.querySelector('video') as HTMLVideoElement)
    expect(screen.queryByTestId('camera-poster')).not.toBeInTheDocument()

    vi.restoreAllMocks()
    stubMedia({ kind: 'stream', socketUrl: '/stream.ws', snapshotUrl: '/snap', streamGeneration: 1 })
    rerender(<CameraPreview deviceId={DEVICE} label="C922" />)

    expect(screen.getByTestId('camera-poster')).toBeInTheDocument()
  })

  it('spins again over a still that returns after the live picture had the box', () => {
    stubMedia({ kind: 'snapshot', snapshotUrl: '/snap' })
    const { rerender } = render(<CameraPreview deviceId={DEVICE} label="C922" refreshMs={0} />)
    fireEvent.load(screen.getByRole('img', { name: /C922/ }))
    expect(screen.queryByRole('progressbar')).not.toBeInTheDocument()

    vi.restoreAllMocks()
    stubMedia({ kind: 'stream', socketUrl: '/stream.ws', snapshotUrl: '/snap' })
    rerender(<CameraPreview deviceId={DEVICE} label="C922" refreshMs={0} />)
    vi.restoreAllMocks()
    stubMedia({ kind: 'snapshot', snapshotUrl: '/snap' })
    rerender(<CameraPreview deviceId={DEVICE} label="C922" refreshMs={0} />)

    expect(screen.getByRole('progressbar', { name: /Connecting to C922/ })).toBeInTheDocument()
  })

  it('shows a labelled skeleton while a camera with no still negotiates', () => {
    stubMedia({ kind: 'stream', webRtcUrl: '/webrtc.ws', socketUrl: null, snapshotUrl: null })

    render(<CameraPreview deviceId={DEVICE} label="C922" />)

    expect(screen.queryByTestId('camera-poster')).not.toBeInTheDocument()
    expect(screen.getByText('Connecting…')).toBeInTheDocument()
  })

  it('falls back to the skeleton when the poster itself fails to load', () => {
    stubMedia({ kind: 'stream', webRtcUrl: '/webrtc.ws', socketUrl: null, snapshotUrl: '/snap' })

    render(<CameraPreview deviceId={DEVICE} label="C922" />)
    fireEvent.error(screen.getByTestId('camera-poster'))

    expect(screen.queryByTestId('camera-poster')).not.toBeInTheDocument()
    expect(screen.getByText('Connecting…')).toBeInTheDocument()
  })

  it('shows a spinner, not the failure icon, while the media verdict loads', () => {
    stubMedia({ kind: 'loading' })

    render(<CameraPreview deviceId={DEVICE} label="C922" />)

    expect(screen.getByRole('progressbar', { name: /Connecting to C922/ })).toBeInTheDocument()
    expect(screen.queryByTestId('VideocamOffIcon')).not.toBeInTheDocument()
  })

  it('spins over a still until its first frame and never again for the later ones', async () => {
    vi.useFakeTimers()
    try {
      stubMedia({ kind: 'snapshot', snapshotUrl: '/snap' })

      render(<CameraPreview deviceId={DEVICE} label="C922" refreshMs={1000} />)
      expect(screen.getByRole('progressbar')).toBeInTheDocument()

      await act(async () => {
        fireEvent.load(screen.getByRole('img', { name: /C922/ }))
      })
      expect(screen.queryByRole('progressbar')).not.toBeInTheDocument()

      await act(async () => {
        await vi.advanceTimersByTimeAsync(1100)
      })
      expect(screen.queryByRole('progressbar')).not.toBeInTheDocument()
    } finally {
      vi.useRealTimers()
    }
  })

  it('stops spinning when the first frame fails, so the wait never outlives the answer', async () => {
    stubMedia({ kind: 'snapshot', snapshotUrl: '/snap' })

    render(<CameraPreview deviceId={DEVICE} label="C922" refreshMs={0} />)
    await act(async () => {
      fireEvent.error(screen.getByRole('img', { name: /C922/ }))
    })

    expect(screen.queryByRole('progressbar')).not.toBeInTheDocument()
  })
})
