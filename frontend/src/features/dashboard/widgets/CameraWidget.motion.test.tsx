import { QueryClientProvider } from '@tanstack/react-query'
import { act, render, screen } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryClient } from '../../../lib/queryClient'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { cameraMotionEventTypes } from '../../../contracts/deviceEventContracts'
import type { CameraEntry, CameraWidget as CameraWidgetType } from '../types'
import { CameraWidget } from './CameraWidget'

const FRONT = '11111111-1111-4111-8111-111111111111'
const BACK = '22222222-2222-4222-8222-222222222222'

const camera = (id: string, deviceId: string): CameraEntry => ({
  id,
  label: `Camera ${id}`,
  source: 'device',
  url: '',
  streamType: 'webrtc',
  refreshIntervalSeconds: 5,
  deviceId,
})

const widget = (...cameras: CameraEntry[]): CameraWidgetType => ({ id: 'cam', type: 'camera', label: null, cameras })

function push(eventType: string, deviceId: string) {
  act(() => {
    window.dispatchEvent(
      new CustomEvent(`reeve:deviceEvent:${deviceId}`, {
        detail: { deviceId, eventType, payload: { eventId: 's1' }, occurredAtUtc: new Date().toISOString() },
      }),
    )
  })
}

const draw = (ui: React.ReactElement) =>
  render(ui, {
    wrapper: ({ children }) => (
      <AppThemeProvider>
        <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
      </AppThemeProvider>
    ),
  })

const started = (deviceId: string) => push(cameraMotionEventTypes.started, deviceId)
const badges = () => screen.queryAllByText('Motion')

describe('CameraWidget motion badge', () => {
  beforeEach(() => vi.useFakeTimers())
  afterEach(() => vi.useRealTimers())

  it('marks the tile of the camera that sees motion, until the stretch has been lit long enough', () => {
    draw(<CameraWidget widget={widget(camera('a', FRONT), camera('b', BACK))} />)
    expect(badges()).toHaveLength(0)

    started(BACK)

    expect(badges()).toHaveLength(1)
    expect(badges()[0].closest('[class*="MuiBox"]')?.parentElement).toHaveTextContent('Camera b')

    push(cameraMotionEventTypes.stopped, BACK)
    act(() => vi.advanceTimersByTime(30_000))
    expect(badges()).toHaveLength(0)
  })

  it('keeps the badge when a camera is added and drops it when the camera points elsewhere', () => {
    const { rerender } = draw(<CameraWidget widget={widget(camera('a', FRONT))} />)
    started(FRONT)

    rerender(<CameraWidget widget={widget(camera('a', FRONT), camera('b', BACK))} />)
    expect(badges()).toHaveLength(1)

    rerender(<CameraWidget widget={widget(camera('a', BACK))} />)
    expect(badges()).toHaveLength(0)
  })
})
