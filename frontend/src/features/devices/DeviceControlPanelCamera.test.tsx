import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { cleanup, render, screen, waitFor } from '@testing-library/react'
import type React from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'

import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { AppThemeProvider } from '../../lib/theme-provider'
import { apiClient } from '../../lib/api'
import { DeviceControlPanel } from './DeviceControlPanel'
import * as media from './camera/useCameraMedia'
import { cameraSocketMock } from '../../test/cameraSocketMock'

const DEVICE_ID = '11111111-2222-3333-4444-555555555555'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

function makeCamera(): TypedDeviceSummary {
  return {
    id: DEVICE_ID,
    deviceType: 'Camera',
    friendlyName: 'C922',
    availability: 'Online',
    isControllable: true,
    effectiveAccess: {
      deviceId: DEVICE_ID,
      canView: true,
      canControl: true,
      resolutionSource: 'RolePermissions',
      overrideMode: null,
    },
    availabilityDescriptor: { deviceType: 'Camera', capabilities: [] },
    canonicalState: {},
    unmappedProperties: [],
  } as unknown as TypedDeviceSummary
}

function renderPanel(ui: React.ReactElement) {
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  return render(
    <QueryClientProvider client={client}>
      <AppThemeProvider>{ui}</AppThemeProvider>
    </QueryClientProvider>,
  )
}

describe('DeviceControlPanel — Camera', () => {
  it('renders the camera surface instead of the unknown-type fallback', () => {
    vi.spyOn(media, 'useCameraMedia').mockReturnValue({
      kind: 'stream',
      socketUrl: '/media/stream.ws',
      streamUrl: '/media/stream.mp4',
      snapshotUrl: '/media/snapshot',
      notice: null,
      maxViewers: 4,
      onMediaError: vi.fn(),
    })

    const { container } = renderPanel(<DeviceControlPanel device={makeCamera()} />)

    expect(container.querySelector('video')).not.toBeNull()
    expect(screen.queryByText(/No specialized UI for this device type/)).not.toBeInTheDocument()
  })
})

describe('DeviceControlPanel — a camera on a list', () => {
  const INFO = {
    snapshot: `/api/devices/${DEVICE_ID}/camera/snapshot`,
    mse: `/api/devices/${DEVICE_ID}/camera/stream.mp4`,
    socket: `/api/devices/${DEVICE_ID}/camera/stream.ws`,
    webRtc: `/api/devices/${DEVICE_ID}/camera/webrtc.ws`,
    maxViewers: 3,
  }

  it('forwards compact, so a card takes a still and opens no session', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue(INFO as never)

    const { container } = renderPanel(<DeviceControlPanel device={makeCamera()} compact />)

    await waitFor(() => expect(container.querySelector('img, video')).not.toBeNull())
    expect(container.querySelector('video')).toBeNull()
    expect(cameraSocketMock.sockets).toHaveLength(0)
  })

  it('opens one without it, which is what makes that assertion able to fail', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue(INFO as never)

    const { container } = renderPanel(<DeviceControlPanel device={makeCamera()} />)

    await waitFor(() => expect(container.querySelector('img, video')).not.toBeNull())
    expect(container.querySelector('video')).not.toBeNull()
    expect(cameraSocketMock.sockets.length).toBeGreaterThan(0)
  })

  it('forwards collapsiblePreview, so the card waits for Show preview', async () => {
    const info = vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue(INFO as never)

    const { container } = renderPanel(<DeviceControlPanel device={makeCamera()} compact collapsiblePreview />)

    expect(screen.getByRole('button', { name: /^Show preview of / })).toBeInTheDocument()
    expect(container.querySelector('img, video')).toBeNull()
    expect(info).not.toHaveBeenCalled()
  })

  it('forwards liveOnDemand, so the full panel waits for Show live', () => {
    const spy = vi.spyOn(media, 'useCameraMedia')

    const { container } = renderPanel(<DeviceControlPanel device={makeCamera()} liveOnDemand />)

    expect(screen.getByRole('button', { name: /^Show live view of / })).toBeInTheDocument()
    expect(container.querySelector('img, video')).toBeNull()
    expect(spy).not.toHaveBeenCalled()
  })
})

describe('DeviceControlPanel — an Offline camera', () => {
  const insideDim = (element: Element | null): boolean => {
    for (let node = element; node !== null; node = node.parentElement) {
      const style = window.getComputedStyle(node)
      if (style.opacity === '0.5' || style.pointerEvents === 'none') return true
    }
    return false
  }

  function offlineCamera(): TypedDeviceSummary {
    const camera = makeCamera() as unknown as Record<string, unknown>
    return {
      ...camera,
      availability: 'Offline',
      availabilityDescriptor: {
        deviceType: 'Camera',
        capabilities: [
          { key: 'camera.livestreamPrivacy', kind: 'Toggle', controllable: true, label: 'Livestream privacy' },
        ],
      },
      canonicalState: { 'camera.livestreamPrivacy': { kind: 'Toggle', toggle: false } },
    } as unknown as TypedDeviceSummary
  }

  it('dims the commands but leaves the picture undimmed', () => {
    vi.spyOn(media, 'useCameraMedia').mockReturnValue({
      kind: 'snapshot',
      webRtcUrl: null,
      socketUrl: null,
      streamUrl: null,
      snapshotUrl: '/media/snapshot',
      notice: null,
      maxViewers: 4,
      webRtcDeadlineMs: 20_000,
      streamGeneration: 0,
      onMediaError: vi.fn(),
      onMediaPlaying: vi.fn(),
      onStillLoaded: vi.fn(),
      onWebRtcFailed: vi.fn(),
    })

    const { container } = renderPanel(<DeviceControlPanel device={offlineCamera()} />)

    expect(insideDim(screen.getByTestId('capability-camera.livestreamPrivacy'))).toBe(true)
    const picture = container.querySelector('img')
    expect(picture, 'the camera rendered no picture').not.toBeNull()
    expect(insideDim(picture)).toBe(false)
  })
})
