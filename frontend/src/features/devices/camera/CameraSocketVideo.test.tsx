import { act, fireEvent, render } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { CameraSocketVideo } from './CameraSocketVideo'
import { cameraSocketMock, lastCameraSocket } from '../../../test/cameraSocketMock'
import type { CameraDiagnostics } from './cameraDiagnostics'

const HANDSHAKE = JSON.stringify({
  type: 'init',
  mimeTypes: ['video/mp4; codecs="avc1.4d0032,mp4a.40.2"', 'video/mp4; codecs="avc1.42000a"'],
})

function positionAt(video: HTMLVideoElement, currentTime: number, bufferedEnd: number) {
  Object.defineProperty(video, 'currentTime', { value: currentTime, writable: true, configurable: true })
  Object.defineProperty(video, 'buffered', {
    configurable: true,
    value: { length: 1, start: () => 0, end: () => bufferedEnd } as unknown as TimeRanges,
  })
  Object.defineProperty(video, 'paused', { value: false, writable: true, configurable: true })
}

async function renderPlayer(onFailed = vi.fn(), muted?: boolean) {
  const onPlaying = vi.fn()
  const reported: Partial<CameraDiagnostics> = {}
  const view = render(
    <CameraSocketVideo
      socketUrl="/api/devices/d1/camera/stream.ws"
      onFailed={onFailed}
      onPlaying={onPlaying}
      onDiagnostics={(patch) => Object.assign(reported, patch)}
      muted={muted}
    />,
  )
  await act(async () => { await Promise.resolve() })
  const video = view.container.querySelector('video')
  if (!video) throw new Error('no video element')
  return { ...view, video, onFailed, onPlaying, reported }
}

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: true })
})

afterEach(() => {
  vi.useRealTimers()
  vi.restoreAllMocks()
})

describe('CameraSocketVideo', () => {
  it('opens the socket on this page origin, as a websocket scheme', async () => {
    await renderPlayer()

    expect(lastCameraSocket().url).toBe(`ws://${window.location.host}/api/devices/d1/camera/stream.ws`)
  })

  it('takes the first codec the browser admits to supporting', async () => {
    cameraSocketMock.supported = ['video/mp4; codecs="avc1.42000a"']
    await renderPlayer()

    act(() => lastCameraSocket().receive(HANDSHAKE))

    expect(cameraSocketMock.sourceBuffers).toHaveLength(1)
    expect(cameraSocketMock.sourceBuffers[0].mimeType).toBe('video/mp4; codecs="avc1.42000a"')
  })

  it('degrades rather than showing a dead element when no codec is supported', async () => {
    cameraSocketMock.supported = []
    const { onFailed } = await renderPlayer()

    act(() => lastCameraSocket().receive(HANDSHAKE))

    expect(onFailed).toHaveBeenCalledOnce()
    expect(cameraSocketMock.sourceBuffers).toHaveLength(0)
  })

  it('feeds arriving media into the source buffer', async () => {
    await renderPlayer()

    act(() => {
      lastCameraSocket().receive(HANDSHAKE)
      lastCameraSocket().receive(new ArrayBuffer(64))
    })

    expect(cameraSocketMock.sourceBuffers[0].appended).toBe(1)
  })

  it('degrades when the socket drops', async () => {
    const { onFailed } = await renderPlayer()

    act(() => lastCameraSocket().fail())

    expect(onFailed).toHaveBeenCalledOnce()
  })

  it('seeks to the live edge when the lag is large', async () => {
    const { video } = await renderPlayer()
    act(() => lastCameraSocket().receive(HANDSHAKE))

    positionAt(video, 100, 110)
    act(() => { vi.advanceTimersByTime(1_000) })

    expect(video.currentTime).toBeCloseTo(109.2, 5)
    expect(video.playbackRate).toBe(1)
  })

  it('closes a small gap by playing slightly faster instead of jumping', async () => {
    const { video } = await renderPlayer()
    act(() => lastCameraSocket().receive(HANDSHAKE))

    positionAt(video, 100, 101.5)
    act(() => { vi.advanceTimersByTime(1_000) })

    expect(video.playbackRate).toBeGreaterThan(1)
    expect(video.currentTime).toBe(100)
  })

  it('returns to normal speed once it has caught up', async () => {
    const { video } = await renderPlayer()
    act(() => lastCameraSocket().receive(HANDSHAKE))

    positionAt(video, 100, 101.5)
    act(() => { vi.advanceTimersByTime(1_000) })
    positionAt(video, 101.4, 101.5)
    act(() => { vi.advanceTimersByTime(1_000) })

    expect(video.playbackRate).toBe(1)
  })

  it('does nothing before anything has buffered', async () => {
    const { video, onFailed } = await renderPlayer()

    act(() => { vi.advanceTimersByTime(5_000) })

    expect(video.playbackRate).toBe(1)
    expect(onFailed).not.toHaveBeenCalled()
  })

  it('resumes an element that stalled while the gap was filling', async () => {
    const { video } = await renderPlayer()
    act(() => lastCameraSocket().receive(HANDSHAKE))
    const play = vi.spyOn(video, 'play').mockReturnValue(undefined as unknown as Promise<void>)
    positionAt(video, 100, 100.2)
    Object.defineProperty(video, 'paused', { value: true, writable: true, configurable: true })

    act(() => { vi.advanceTimersByTime(1_000) })

    expect(play).toHaveBeenCalled()
  })

  it('degrades when the decoder rejects the media', async () => {
    const { video, onFailed } = await renderPlayer()
    act(() => lastCameraSocket().receive(HANDSHAKE))

    fireEvent.error(video)

    expect(onFailed).toHaveBeenCalledOnce()
  })

  it('gives the viewer slot back when it goes away', async () => {
    const { unmount } = await renderPlayer()
    const socket = lastCameraSocket()

    unmount()

    expect(socket.closed).toBe(true)
  })

  it('does not reconnect when its callbacks change identity', async () => {
    const view = render(
      <CameraSocketVideo socketUrl="/s.ws" onFailed={vi.fn()} onPlaying={vi.fn()} />,
    )
    await act(async () => { await Promise.resolve() })

    view.rerender(<CameraSocketVideo socketUrl="/s.ws" onFailed={vi.fn()} onPlaying={vi.fn()} />)

    expect(cameraSocketMock.sockets).toHaveLength(1)
  })

  it('reports failure once, however many times the socket complains', async () => {
    const { onFailed } = await renderPlayer()

    act(() => {
      lastCameraSocket().fail()
      lastCameraSocket().fail()
    })

    expect(onFailed).toHaveBeenCalledOnce()
  })
})

describe('CameraSocketVideo diagnostics', () => {
  it('names its own rung before the handshake arrives', async () => {
    const { reported } = await renderPlayer()

    expect(reported).toMatchObject({ transport: 'fmp4', phase: 'connecting' })
  })

  it('names the codecs of the type this browser actually opened', async () => {
    cameraSocketMock.supported = ['video/mp4; codecs="avc1.42000a"']
    const { reported } = await renderPlayer()

    act(() => lastCameraSocket().receive(HANDSHAKE))

    expect(reported).toMatchObject({ phase: 'connected', video: 'H264', audio: null })
  })

  it('says it is playing only once the element is', async () => {
    const { reported, video } = await renderPlayer()
    act(() => lastCameraSocket().receive(HANDSHAKE))
    expect(reported.phase).toBe('connected')

    fireEvent.playing(video)

    expect(reported.phase).toBe('playing')
  })

  it('reports no picture once it has given up', async () => {
    const { onPlaying, video } = await renderPlayer()
    act(() => lastCameraSocket().receive(HANDSHAKE))

    act(() => lastCameraSocket().close())
    fireEvent.playing(video)

    expect(onPlaying).not.toHaveBeenCalled()
  })

  it('says so when the socket goes', async () => {
    const { reported } = await renderPlayer()
    act(() => lastCameraSocket().receive(HANDSHAKE))

    act(() => lastCameraSocket().close())

    expect(reported.phase).toBe('failed')
  })

  it('starts muted and unmutes only when it is told to', async () => {
    const silent = await renderPlayer()
    expect(silent.video.muted).toBe(true)
    silent.unmount()

    const loud = await renderPlayer(vi.fn(), false)

    expect(loud.video.muted).toBe(false)
  })
})
