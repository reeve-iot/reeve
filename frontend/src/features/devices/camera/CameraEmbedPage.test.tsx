import { useSyncExternalStore } from 'react'
import { act, cleanup, fireEvent, screen, waitFor } from '@testing-library/react'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'

import { renderApp, warmUpRoute } from '../../../test/render'
import * as media from './useCameraMedia'

const DEVICE_ID = '11111111-2222-3333-4444-555555555555'

afterEach(() => {
  cleanup()
  delete window.reeveEmbedZoomable
  vi.restoreAllMocks()
})

const transformOf = (el: HTMLElement) =>
  el.style.transform.replace(/translate\((-?[\d.]+px)\)/, 'translate($1, 0px)')

function mediaVerdict(overrides: Partial<media.CameraMedia> = {}): media.CameraMedia {
  return {
    kind: 'stream',
    webRtcUrl: null,
    socketUrl: '/api/devices/x/media/stream.ws',
    streamUrl: '/api/devices/x/media/stream',
    snapshotUrl: '/api/devices/x/media/snapshot',
    notice: null,
    maxViewers: 3,
    webRtcDeadlineMs: 20_000,
    streamGeneration: 0,
    onMediaError: vi.fn(),
    onMediaPlaying: vi.fn(),
    onStillLoaded: vi.fn(),
    onWebRtcFailed: vi.fn(),
    ...overrides,
  }
}

function stubMedia(overrides: Partial<media.CameraMedia> = {}) {
  vi.spyOn(media, 'useCameraMedia').mockReturnValue(mediaVerdict(overrides))
}

async function warmUpEmbed() {
  stubMedia()
  await warmUpRoute(
    { path: `/embed/camera/${DEVICE_ID}` },
    (wait) => waitFor(() => expect(document.querySelector('video')).not.toBeNull(), wait),
  )
  vi.restoreAllMocks()
}

const FRAME = { width: 400, height: 300 }

async function openEmbed(search = '') {
  const view = await renderApp({ path: `/embed/camera/${DEVICE_ID}${search}` })
  const frame = view.container.querySelector<HTMLElement>('[data-theme="dark"]')!
  vi.spyOn(frame, 'getBoundingClientRect').mockImplementation(
    () => ({ left: 0, top: 0, right: FRAME.width, bottom: FRAME.height, ...FRAME, x: 0, y: 0, toJSON: () => ({}) }) as DOMRect,
  )
  const picture = (view.container.querySelector('video') ?? view.container.querySelector('img'))?.parentElement as HTMLElement
  return { ...view, frame, picture }
}

const setZoomable = (on: boolean) => act(() => window.reeveEmbed?.setZoomable(on))
const down = (el: Element, id: number, x: number, y: number) =>
  fireEvent.pointerDown(el, { pointerId: id, clientX: x, clientY: y, isPrimary: id !== 2 })
const move = (el: Element, id: number, x: number, y: number) =>
  fireEvent.pointerMove(el, { pointerId: id, clientX: x, clientY: y })
const up = (el: Element, id: number, x: number, y: number) =>
  fireEvent.pointerUp(el, { pointerId: id, clientX: x, clientY: y })

function pinchOut(el: Element) {
  down(el, 1, 180, 150)
  down(el, 2, 220, 150)
  move(el, 1, 160, 150)
  move(el, 2, 240, 150)
  up(el, 1, 160, 150)
  up(el, 2, 240, 150)
}

describe('CameraEmbedPage zoom', () => {
  beforeAll(warmUpEmbed, 300_000)

  it('leaves the picture alone until the host switches zoom on', async () => {
    stubMedia()
    const { frame, picture } = await openEmbed()

    pinchOut(frame)

    expect(transformOf(picture)).toBe('')
    expect(frame.style.touchAction).toBe('')
  })

  it('zooms from the start when the host spoke before the page had mounted', async () => {
    stubMedia()
    window.reeveEmbedZoomable = true
    const { frame, picture } = await openEmbed()

    pinchOut(frame)

    expect(transformOf(picture)).toBe('translate(-200px, -150px) scale(2)')
  })

  it('stays off when the host left it off before the page mounted', async () => {
    stubMedia()
    window.reeveEmbedZoomable = false
    const { frame, picture } = await openEmbed()

    pinchOut(frame)

    expect(transformOf(picture)).toBe('')
  })

  it('zooms on a pinch and sends no request while doing it', async () => {
    stubMedia()
    const { frame, picture } = await openEmbed()
    await setZoomable(true)
    const fetchSpy = vi.spyOn(globalThis, 'fetch')

    pinchOut(frame)

    expect(transformOf(picture)).toBe('translate(-200px, -150px) scale(2)')
    expect(frame.style.touchAction).toBe('none')
    expect(fetchSpy).not.toHaveBeenCalled()
  })

  it('reads the frame once per touch-down and not once per move, so a pinch forces no layout', async () => {
    stubMedia()
    const { frame, picture } = await openEmbed()
    await setZoomable(true)
    down(frame, 1, 180, 150)
    down(frame, 2, 220, 150)
    const layoutReads = vi.spyOn(frame, 'getBoundingClientRect')
    layoutReads.mockClear()

    for (let step = 1; step <= 10; step++) {
      move(frame, 1, 180 - step * 2, 150)
      move(frame, 2, 220 + step * 2, 150)
    }

    expect(layoutReads).not.toHaveBeenCalled()
    expect(transformOf(picture)).toContain('scale(')
  })

  it('stops at the zoom cap', async () => {
    stubMedia()
    const { frame, picture } = await openEmbed()
    await setZoomable(true)

    down(frame, 1, 195, 150)
    down(frame, 2, 205, 150)
    move(frame, 1, 0, 150)
    move(frame, 2, 400, 150)

    expect(transformOf(picture)).toContain('scale(4)')
  })

  it('pans with one finger while zoomed and keeps the picture edges at the frame', async () => {
    stubMedia()
    const { frame, picture } = await openEmbed()
    await setZoomable(true)
    pinchOut(frame)

    down(frame, 3, 100, 100)
    move(frame, 3, 150, 130)
    expect(transformOf(picture)).toBe('translate(-150px, -120px) scale(2)')

    move(frame, 3, 900, 900)
    expect(transformOf(picture)).toBe('translate(0px, 0px) scale(2)')

    move(frame, 3, -900, -900)
    expect(transformOf(picture)).toBe('translate(-400px, -300px) scale(2)')
  })

  it('does not pan a picture that is at fit', async () => {
    stubMedia()
    const { frame, picture } = await openEmbed()
    await setZoomable(true)

    down(frame, 1, 100, 100)
    move(frame, 1, 200, 200)

    expect(transformOf(picture)).toBe('')
  })

  it('stops a wide picture at its own top and bottom edges, not the frame\'s', async () => {
    stubMedia()
    const { container, frame, picture } = await openEmbed()
    const video = container.querySelector('video')!
    Object.defineProperty(video, 'videoWidth', { value: 1600 })
    Object.defineProperty(video, 'videoHeight', { value: 900 })
    await setZoomable(true)
    pinchOut(frame)

    down(frame, 3, 100, 100)
    move(frame, 3, 100, 900)
    expect(transformOf(picture)).toBe('translate(-200px, -75px) scale(2)')

    move(frame, 3, 100, -900)
    expect(transformOf(picture)).toBe('translate(-200px, -225px) scale(2)')
  })

  it('pulls the pan back to the picture\'s edges once the picture reports its size', async () => {
    stubMedia()
    const { container, frame, picture } = await openEmbed()
    const video = container.querySelector('video')!
    await setZoomable(true)
    pinchOut(frame)
    down(frame, 3, 100, 100)
    move(frame, 3, 100, -900)
    up(frame, 3, 100, -900)
    expect(transformOf(picture)).toBe('translate(-200px, -300px) scale(2)')

    Object.defineProperty(video, 'videoWidth', { value: 1600 })
    Object.defineProperty(video, 'videoHeight', { value: 900 })
    act(() => {
      video.dispatchEvent(new Event('loadedmetadata'))
    })

    expect(transformOf(picture)).toBe('translate(-200px, -225px) scale(2)')
  })

  it('keeps a tall picture centred sideways while it is narrower than the frame', async () => {
    stubMedia()
    const { container, frame, picture } = await openEmbed()
    const video = container.querySelector('video')!
    Object.defineProperty(video, 'videoWidth', { value: 900 })
    Object.defineProperty(video, 'videoHeight', { value: 1600 })
    await setZoomable(true)
    pinchOut(frame)

    down(frame, 3, 100, 100)
    move(frame, 3, 900, 900)

    expect(transformOf(picture)).toBe('translate(-200px, 0px) scale(2)')
  })

  it('takes a new gesture after a finger\'s release was lost', async () => {
    stubMedia()
    const { frame, picture } = await openEmbed()
    await setZoomable(true)
    down(frame, 1, 180, 150)
    down(frame, 2, 220, 150)

    pinchOut(frame)

    expect(transformOf(picture)).toBe('translate(-200px, -150px) scale(2)')
  })

  it('ignores gestures while the picture is not shown, so it does not appear zoomed later', async () => {
    let current = mediaVerdict({ kind: 'loading', streamUrl: null, socketUrl: null, snapshotUrl: null })
    const listeners = new Set<() => void>()
    vi.spyOn(media, 'useCameraMedia').mockImplementation(() =>
      useSyncExternalStore(
        (listener) => {
          listeners.add(listener)
          return () => listeners.delete(listener)
        },
        () => current,
      ),
    )
    const { container, frame } = await openEmbed()
    await setZoomable(true)

    pinchOut(frame)
    current = mediaVerdict()
    act(() => listeners.forEach((listener) => listener()))

    expect(container.querySelector('video')!.parentElement!.style.transform).toBe('')
  })

  it('returns to fit on a double tap, and not on a single one', async () => {
    vi.useFakeTimers({ toFake: ['Date'] })
    try {
      stubMedia()
      const { frame, picture } = await openEmbed()
      await setZoomable(true)
      pinchOut(frame)

      down(frame, 1, 50, 50)
      up(frame, 1, 50, 50)
      expect(transformOf(picture)).not.toBe('')

      vi.setSystemTime(Date.now() + 120)
      down(frame, 1, 52, 51)
      up(frame, 1, 52, 51)
      expect(transformOf(picture)).toBe('')
    } finally {
      vi.useRealTimers()
    }
  })

  it('does not count two slow taps as a double tap', async () => {
    vi.useFakeTimers({ toFake: ['Date'] })
    try {
      stubMedia()
      const { frame, picture } = await openEmbed()
      await setZoomable(true)
      pinchOut(frame)

      down(frame, 1, 50, 50)
      up(frame, 1, 50, 50)
      vi.setSystemTime(Date.now() + 900)
      down(frame, 1, 50, 50)
      up(frame, 1, 50, 50)

      expect(transformOf(picture)).not.toBe('')
    } finally {
      vi.useRealTimers()
    }
  })

  it('returns to fit when the host leaves full screen, and stops claiming touches', async () => {
    stubMedia()
    const { frame, picture } = await openEmbed()
    await setZoomable(true)
    pinchOut(frame)

    await setZoomable(false)
    expect(transformOf(picture)).toBe('')
    expect(frame.style.touchAction).toBe('')

    pinchOut(frame)
    expect(transformOf(picture)).toBe('')
  })

  it('keeps the zoom through a resize and pulls the pan back inside the smaller frame', async () => {
    stubMedia()
    const { frame, picture } = await openEmbed()
    await setZoomable(true)
    pinchOut(frame)
    down(frame, 3, 100, 100)
    move(frame, 3, -900, -900)
    up(frame, 3, -900, -900)

    vi.spyOn(frame, 'getBoundingClientRect').mockImplementation(
      () => ({ left: 0, top: 0, right: 200, bottom: 150, width: 200, height: 150, x: 0, y: 0, toJSON: () => ({}) }) as DOMRect,
    )
    act(() => {
      window.dispatchEvent(new Event('resize'))
    })

    expect(transformOf(picture)).toBe('translate(-200px, -150px) scale(2)')
  })

  it('zooms the picture whatever transport plays it, and leaves the notice strip unscaled', async () => {
    stubMedia({ kind: 'snapshot', socketUrl: null, streamUrl: null, notice: 'Showing snapshots' })
    const { container, frame, picture } = await openEmbed()
    await setZoomable(true)

    pinchOut(frame)

    expect(transformOf(picture)).toBe('translate(-200px, -150px) scale(2)')
    expect(picture).toContainElement(container.querySelector('img'))
    expect(picture).not.toContainElement(screen.getByText('Showing snapshots'))
  })
})

describe('CameraEmbedPage', () => {
  beforeAll(warmUpEmbed, 300_000)

  it('shows the picture and none of the application shell', async () => {
    stubMedia()

    const { container } = await renderApp({ path: `/embed/camera/${DEVICE_ID}` })

    expect(container.querySelector('video')?.getAttribute('data-camera-socket'))
      .toBe('/api/devices/x/media/stream.ws')
    expect(screen.queryByRole('link', { name: 'Dashboard' })).not.toBeInTheDocument()
    expect(screen.queryByRole('navigation')).not.toBeInTheDocument()
  })

  it('plays the picture with sound only when the host asks for audio', async () => {
    stubMedia()

    const silent = await renderApp({ path: `/embed/camera/${DEVICE_ID}` })
    const silentVideo = silent.container.querySelector('video')
    expect(silentVideo?.muted).toBe(true)
    silent.unmount()

    const loud = await renderApp({ path: `/embed/camera/${DEVICE_ID}?audio=1` })
    expect(loud.container.querySelector('video')?.muted).toBe(false)
  })

  it('keeps the picture silent for any other audio value', async () => {
    stubMedia()

    const { container } = await renderApp({ path: `/embed/camera/${DEVICE_ID}?audio=0` })

    expect(container.querySelector('video')?.muted).toBe(true)
  })

  it('asks the transport about the camera named in the path', async () => {
    stubMedia()

    await renderApp({ path: `/embed/camera/${DEVICE_ID}` })

    expect(media.useCameraMedia).toHaveBeenCalledWith(DEVICE_ID)
  })

  it('answers an anonymous load with the camera surface, not a login form', async () => {
    stubMedia({ kind: 'unavailable', streamUrl: null, snapshotUrl: null, notice: 'This camera is not available right now.' })

    await renderApp({ path: `/embed/camera/${DEVICE_ID}`, status: 'anonymous', user: null })

    expect(await screen.findByText('This camera is not available right now.')).toBeInTheDocument()
    expect(screen.queryByLabelText(/password/i)).not.toBeInTheDocument()
  })
})

describe('CameraEmbedPage picture state', () => {
  beforeAll(warmUpEmbed, 300_000)

  const still = { kind: 'snapshot', socketUrl: null, streamUrl: null } as const

  it('says connecting until the first frame has loaded, then live', async () => {
    stubMedia(still)
    const { container } = await openEmbed()

    expect(window.reeveEmbed?.pictureState()).toBe('connecting')

    fireEvent.load(container.querySelector('img') as HTMLImageElement)

    expect(window.reeveEmbed?.pictureState()).toBe('live')
  })

  it('says failed while the page shows its no-picture message', async () => {
    stubMedia({ kind: 'unavailable', socketUrl: null, streamUrl: null, snapshotUrl: null, notice: 'This camera is not available right now.' })
    await openEmbed()

    expect(window.reeveEmbed?.pictureState()).toBe('failed')
  })
})
