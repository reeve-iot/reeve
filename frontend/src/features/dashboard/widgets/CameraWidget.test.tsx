import { screen, waitFor, fireEvent } from '@testing-library/react'
import { afterEach, describe, expect, it, vi, beforeEach } from 'vitest'
import { render } from '../../../test/render'
import { CameraWidget } from './CameraWidget'
import type { CameraWidget as CameraWidgetType, CameraEntry } from '../types'
import * as media from '../../devices/camera/useCameraMedia'
import Hls from 'hls.js'

const urlWidget = (overrides: Partial<CameraEntry> = {}): CameraWidgetType => ({
  id: 'cam-1',
  type: 'camera',
  label: 'Cameras',
  cameras: [
    {
      id: 'c1',
      label: 'Test Camera',
      url: 'https://camera.local/snapshot.jpg',
      streamType: 'snapshot',
      refreshIntervalSeconds: 5,
      ...overrides,
    },
  ],
})

const makeCameraEntry = (overrides: Partial<CameraEntry> = {}): CameraEntry => ({
  id: 'c1',
  label: 'Camera 1',
  url: 'https://camera.local/snapshot.jpg',
  streamType: 'snapshot',
  refreshIntervalSeconds: 5,
  ...overrides,
})

function startAll() {
  screen.queryAllByRole('button', { name: /^Show live view of / }).forEach((button) => fireEvent.click(button))
}

describe('CameraWidget', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    Object.defineProperty(HTMLVideoElement.prototype, 'canPlayType', {
      value: () => 'probably',
      configurable: true,
    })
  })

  describe('URL camera', () => {
    it('renders img with versioned URL', () => {
      render(<CameraWidget widget={urlWidget()} />)
      startAll()

      const img = screen.getByRole('img', { name: 'Test Camera' })
      expect(img).toBeInTheDocument()
      expect(img.getAttribute('src')).toMatch(/snapshot\.jpg\?v=/)
    })

    it('shows fallback when URL is empty', () => {
      render(<CameraWidget widget={urlWidget({ url: '' })} />)
      startAll()

      expect(screen.queryByRole('img')).not.toBeInTheDocument()
      expect(screen.getByText('No camera URL provided')).toBeInTheDocument()
    })

    it('shows fallback on image error', async () => {
      render(<CameraWidget widget={urlWidget()} />)
      startAll()

      const img = screen.getByRole('img')
      img.dispatchEvent(new Event('error'))

      await waitFor(() => {
        expect(screen.queryByRole('img')).not.toBeInTheDocument()
        expect(screen.getByText('Camera stream failed')).toBeInTheDocument()
      })
    })
  })

  describe('before the viewer asks', () => {
    it('fetches nothing for a URL camera: no image, no video, only the button', () => {
      const { container } = render(<CameraWidget widget={urlWidget()} />)

      expect(container.querySelector('img, video')).toBeNull()
      expect(screen.getByRole('button', { name: 'Show live view of Test Camera' })).toBeInTheDocument()
    })

    it('starts the picture on the tap, without opening fullscreen', () => {
      const { container } = render(<CameraWidget widget={urlWidget()} />)

      fireEvent.click(screen.getByRole('button', { name: 'Show live view of Test Camera' }))

      expect(container.querySelector('img')).not.toBeNull()
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })
  })

  describe('mjpeg mode', () => {
    it('renders img with exact URL (no versioning)', () => {
      render(
        <CameraWidget widget={urlWidget({ streamType: 'mjpeg', url: 'http://camera.local/mjpeg' })} />,
      )
      startAll()

      const img = screen.getByRole('img', { name: 'Test Camera' })
      expect(img).toBeInTheDocument()
      expect(img).toHaveAttribute('src', 'http://camera.local/mjpeg')
    })

    it('shows fallback on mjpeg image error', async () => {
      render(
        <CameraWidget widget={urlWidget({ streamType: 'mjpeg', url: 'http://camera.local/mjpeg' })} />,
      )
      startAll()

      const img = screen.getByRole('img')
      img.dispatchEvent(new Event('error'))

      await waitFor(() => {
        expect(screen.queryByRole('img')).not.toBeInTheDocument()
        expect(screen.getByText('Camera stream failed')).toBeInTheDocument()
      })
    })
  })

  describe('hls mode', () => {
    it('renders video element when Hls.isSupported() is true', () => {
      vi.mocked(Hls.isSupported).mockReturnValue(true)

      render(
        <CameraWidget
          widget={urlWidget({ streamType: 'hls', url: 'https://camera.local/stream.m3u8' })}
        />,
      )
      startAll()

      const video = document.querySelector('video')
      expect(video).toBeInTheDocument()
    })

    it('sets up hls.js playback when Hls.isSupported() returns true', () => {
      vi.mocked(Hls.isSupported).mockReturnValue(true)

      render(
        <CameraWidget
          widget={urlWidget({ streamType: 'hls', url: 'https://camera.local/stream.m3u8' })}
        />,
      )
      startAll()

      expect(document.querySelector('video')).toBeInTheDocument()
      expect(screen.queryByText('Camera stream failed')).not.toBeInTheDocument()
    })

    it('falls back to fallback UI when Hls.isSupported() is false and native HLS unavailable', () => {
      vi.mocked(Hls.isSupported).mockReturnValue(false)

      Object.defineProperty(HTMLVideoElement.prototype, 'canPlayType', {
        value: () => '',
        configurable: true,
      })

      render(
        <CameraWidget
          widget={urlWidget({ streamType: 'hls', url: 'https://camera.local/stream.m3u8' })}
        />,
      )
      startAll()

      expect(screen.getByText('Camera stream failed')).toBeInTheDocument()
      expect(document.querySelector('video')).not.toBeInTheDocument()
    })
  })

  describe('multi-camera grid', () => {
    it('renders N tiles for N cameras', () => {
      const widget: CameraWidgetType = {
        id: 'cam-multi',
        type: 'camera',
        label: null,
        cameras: [
          makeCameraEntry({ id: 'c1', label: 'Cam 1', url: 'http://cam.local/1.jpg' }),
          makeCameraEntry({ id: 'c2', label: 'Cam 2', url: 'http://cam.local/2.jpg' }),
          makeCameraEntry({ id: 'c3', label: 'Cam 3', url: 'http://cam.local/3.jpg' }),
          makeCameraEntry({ id: 'c4', label: 'Cam 4', url: 'http://cam.local/4.jpg' }),
        ],
      }

      render(<CameraWidget widget={widget} />)
      startAll()

      const imgs = screen.getAllByRole('img')
      expect(imgs).toHaveLength(4)
    })

    it('renders single camera at full size', () => {
      const widget: CameraWidgetType = {
        id: 'cam-single',
        type: 'camera',
        label: null,
        cameras: [makeCameraEntry({ id: 'c1', label: 'Solo Cam', url: 'http://cam.local/solo.jpg' })],
      }

      render(<CameraWidget widget={widget} />)
      startAll()

      const imgs = screen.getAllByRole('img')
      expect(imgs).toHaveLength(1)
    })

    it('shows "No cameras configured" when cameras array is empty', () => {
      const widget: CameraWidgetType = {
        id: 'cam-empty',
        type: 'camera',
        label: null,
        cameras: [],
      }

      render(<CameraWidget widget={widget} />)
      startAll()

      expect(screen.getByText('No cameras configured')).toBeInTheDocument()
      expect(screen.queryByRole('img')).not.toBeInTheDocument()
    })

    it('renders 9 cameras in a 3-column grid', () => {
      const cameras = Array.from({ length: 9 }, (_, i) =>
        makeCameraEntry({ id: `c${i}`, label: `Cam ${i + 1}`, url: `http://cam.local/${i}.jpg` }),
      )
      const widget: CameraWidgetType = { id: 'cam-9', type: 'camera', label: null, cameras }

      render(<CameraWidget widget={widget} />)
      startAll()

      const imgs = screen.getAllByRole('img')
      expect(imgs).toHaveLength(9)
    })
  })

  describe('fullscreen overlay', () => {
    it('opens fullscreen dialog when camera tile is clicked', async () => {
      const widget: CameraWidgetType = {
        id: 'cam-1',
        type: 'camera',
        label: null,
        cameras: [makeCameraEntry({ id: 'c1', label: 'Test Cam', url: 'http://cam.local/1.jpg' })],
      }

      render(<CameraWidget widget={widget} />)
      startAll()

      const img = screen.getByRole('img', { name: 'Test Cam' })
      fireEvent.click(img)

      await waitFor(() => {
        expect(screen.getByRole('dialog')).toBeInTheDocument()
      })
    })

    it('closes fullscreen dialog when close button is clicked', async () => {
      const widget: CameraWidgetType = {
        id: 'cam-1',
        type: 'camera',
        label: null,
        cameras: [makeCameraEntry({ id: 'c1', label: 'Test Cam', url: 'http://cam.local/1.jpg' })],
      }

      render(<CameraWidget widget={widget} />)
      startAll()

      const img = screen.getByRole('img', { name: 'Test Cam' })
      fireEvent.click(img)

      await waitFor(() => {
        expect(screen.getByRole('dialog')).toBeInTheDocument()
      })

      const closeBtn = screen.getByRole('button', { name: /close fullscreen/i })
      fireEvent.click(closeBtn)

      await waitFor(() => {
        expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
      })
    })

    it('shows camera label in fullscreen header', async () => {
      const widget: CameraWidgetType = {
        id: 'cam-1',
        type: 'camera',
        label: null,
        cameras: [makeCameraEntry({ id: 'c1', label: 'Garden Camera', url: 'http://cam.local/1.jpg' })],
      }

      render(<CameraWidget widget={widget} />)
      startAll()

      const img = screen.getByRole('img', { name: 'Garden Camera' })
      fireEvent.click(img)

      await waitFor(() => {
        expect(screen.getByRole('dialog')).toBeInTheDocument()
      })

      expect(screen.getAllByText('Garden Camera').length).toBeGreaterThanOrEqual(1)
    })
  })

  describe('device source', () => {
    afterEach(() => {
      vi.restoreAllMocks()
    })

    beforeEach(() => {
      vi.spyOn(media, 'useCameraMedia').mockReturnValue({
        kind: 'stream',
        socketUrl: '/api/devices/dev-1/camera/stream.ws',
        streamUrl: '/api/devices/dev-1/camera/stream.mp4',
        snapshotUrl: '/api/devices/dev-1/camera/snapshot',
        notice: null,
        maxViewers: 4,
        onMediaError: vi.fn(),
      })
    })

    it('draws a device camera through the backend proxy, not through entry.url', () => {
      const widget: CameraWidgetType = {
        id: 'cam-1',
        type: 'camera',
        label: null,
        cameras: [
          makeCameraEntry({
            id: 'c1',
            label: 'C922',
            source: 'device',
            deviceId: 'dev-1',
            url: 'https://camera.local/snapshot.jpg',
          }),
        ],
      }

      const { container } = render(<CameraWidget widget={widget} />)
      fireEvent.click(screen.getByRole('button', { name: 'Show live view of C922' }))

      expect(container.querySelector('video')?.getAttribute('data-camera-socket')).toBe(
        '/api/devices/dev-1/camera/stream.ws',
      )
      expect(container.innerHTML).not.toContain('camera.local')
    })

    it('starts nothing on its own: no media subscription until Show live', () => {
      const widget: CameraWidgetType = {
        id: 'cam-1',
        type: 'camera',
        label: null,
        cameras: [makeCameraEntry({ id: 'c1', label: 'C922', source: 'device', deviceId: 'dev-1' })],
      }

      const { container } = render(<CameraWidget widget={widget} />)

      expect(media.useCameraMedia).not.toHaveBeenCalled()
      expect(container.querySelector('video, img')).toBeNull()
      expect(screen.getByRole('button', { name: 'Show live view of C922' })).toBeInTheDocument()
    })

    it('starts the picture in place without opening fullscreen', () => {
      const widget: CameraWidgetType = {
        id: 'cam-1',
        type: 'camera',
        label: null,
        cameras: [makeCameraEntry({ id: 'c1', label: 'C922', source: 'device', deviceId: 'dev-1' })],
      }

      const { container } = render(<CameraWidget widget={widget} />)
      fireEvent.click(screen.getByRole('button', { name: 'Show live view of C922' }))

      expect(container.querySelectorAll('video')).toHaveLength(1)
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })

    it('says the device is missing rather than falling back to the stale URL', () => {
      const widget: CameraWidgetType = {
        id: 'cam-1',
        type: 'camera',
        label: null,
        cameras: [makeCameraEntry({ id: 'c1', source: 'device', url: 'https://camera.local/snapshot.jpg' })],
      }

      const { container } = render(<CameraWidget widget={widget} />)

      expect(screen.getByText('No camera device selected')).toBeInTheDocument()
      expect(container.innerHTML).not.toContain('camera.local')
    })

    it('does not spend a second viewer slot when the same camera goes fullscreen', async () => {
      const widget: CameraWidgetType = {
        id: 'cam-1',
        type: 'camera',
        label: null,
        cameras: [makeCameraEntry({ id: 'c1', label: 'C922', source: 'device', deviceId: 'dev-1' })],
      }

      const { container } = render(<CameraWidget widget={widget} />)
      fireEvent.click(screen.getByRole('button', { name: 'Show live view of C922' }))
      expect(container.querySelectorAll('video')).toHaveLength(1)

      fireEvent.click(container.querySelector('video')!)
      await waitFor(() => expect(screen.getByRole('dialog')).toBeInTheDocument())

      expect(document.querySelectorAll('video')).toHaveLength(1)
    })

    it('opens the fullscreen picture live, because the tap that opened it asked for it', async () => {
      const widget: CameraWidgetType = {
        id: 'cam-1',
        type: 'camera',
        label: null,
        cameras: [makeCameraEntry({ id: 'c1', label: 'C922', source: 'device', deviceId: 'dev-1' })],
      }

      const { container } = render(<CameraWidget widget={widget} />)
      fireEvent.click(container.querySelector('[data-testid="camera-widget-live-gate"]')!)

      await waitFor(() => expect(screen.getByRole('dialog')).toBeInTheDocument())
      expect(document.querySelectorAll('video')).toHaveLength(1)
    })

    it('stops the stream when fullscreen closes and waits for a new tap', async () => {
      const widget: CameraWidgetType = {
        id: 'cam-1',
        type: 'camera',
        label: null,
        cameras: [makeCameraEntry({ id: 'c1', label: 'C922', source: 'device', deviceId: 'dev-1' })],
      }

      const { container } = render(<CameraWidget widget={widget} />)
      fireEvent.click(container.querySelector('[data-testid="camera-widget-live-gate"]')!)
      await waitFor(() => expect(screen.getByRole('dialog')).toBeInTheDocument())

      fireEvent.click(screen.getByLabelText('close fullscreen'))

      await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
      expect(document.querySelectorAll('video')).toHaveLength(0)
      expect(screen.getByRole('button', { name: 'Show live view of C922' })).toBeInTheDocument()
    })

    it('mixes a URL camera and a device camera in one grid', () => {
      const widget: CameraWidgetType = {
        id: 'cam-1',
        type: 'camera',
        label: null,
        cameras: [
          makeCameraEntry({ id: 'c1', label: 'Frigate front door', url: 'https://frigate.local/front.jpg' }),
          makeCameraEntry({ id: 'c2', label: 'C922', source: 'device', deviceId: 'dev-1' }),
        ],
      }

      const { container } = render(<CameraWidget widget={widget} />)
      startAll()

      expect(screen.getByRole('img', { name: 'Frigate front door' }).getAttribute('src')).toContain(
        'frigate.local/front.jpg',
      )
      expect(container.querySelector('video')?.getAttribute('data-camera-socket')).toBe(
        '/api/devices/dev-1/camera/stream.ws',
      )
    })
  })
})
