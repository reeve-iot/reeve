import { act, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { CapabilityKind } from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/http'
import { render } from '../../../test/render'
import type { DeviceEventLogResponse } from '../../../contracts/generated/devices'
import { DeviceEventHistorySection } from './DeviceEventHistorySection'

const DEVICE_ID = '22222222-2222-4222-8222-222222222222'

function event(overrides: Partial<DeviceEventLogResponse>): DeviceEventLogResponse {
  return {
    id: '33333333-3333-4333-8333-333333333333',
    deviceId: DEVICE_ID,
    eventType: 'camera.objectDetected',
    occurredAtUtc: new Date().toISOString(),
    ...overrides,
  } as DeviceEventLogResponse
}

afterEach(() => {
  vi.useRealTimers()
  vi.restoreAllMocks()
})

describe('DeviceEventHistorySection', () => {
  it('asks for the newest events of this device alone', async () => {
    const list = vi.spyOn(apiClient.events, 'list').mockResolvedValue([])

    render(<DeviceEventHistorySection deviceId={DEVICE_ID} />)

    await waitFor(() => expect(list).toHaveBeenCalled())
    expect(list).toHaveBeenCalledWith({ deviceId: DEVICE_ID, limit: 30 }, expect.anything())
  })

  it('shows what a detector reported, not just that something happened', async () => {
    vi.spyOn(apiClient.events, 'list').mockResolvedValue([
      event({ id: '33333333-3333-4333-8333-333333333331', objectClass: 'person', confidence: 0.82 }),
      event({
        id: '33333333-3333-4333-8333-333333333332',
        eventType: 'camera.plateRecognized',
        plate: 'WX12345',
        plateScore: 0.91,
      }),
      event({
        id: '33333333-3333-4333-8333-333333333333',
        eventType: 'camera.soundDetected',
        soundClass: 'crying',
      }),
    ])

    render(<DeviceEventHistorySection deviceId={DEVICE_ID} />)

    expect(await screen.findByText('camera.objectDetected')).toBeInTheDocument()
    expect(screen.getByText('person')).toBeInTheDocument()
    expect(screen.getByText('WX12345')).toBeInTheDocument()
    expect(screen.getByText('crying')).toBeInTheDocument()
    expect(screen.getByText('82 %')).toBeInTheDocument()
    expect(screen.getByText('91 %')).toBeInTheDocument()
    expect(screen.getByText(/^Recent events \(3\)/)).toBeInTheDocument()
  })

  it('draws nothing while loading and when the device has reported nothing', async () => {
    const list = vi.spyOn(apiClient.events, 'list').mockResolvedValue([])

    const { container } = render(<DeviceEventHistorySection deviceId={DEVICE_ID} />)
    expect(container).toBeEmptyDOMElement()

    await waitFor(() => expect(list).toHaveBeenCalled())
    await act(async () => { await Promise.resolve() })
    expect(container).toBeEmptyDOMElement()
    expect(screen.queryByText(/Recent events/)).not.toBeInTheDocument()
  })

  it('picks up an event pushed while the page is open, without a reload', async () => {
    const list = vi.spyOn(apiClient.events, 'list')
      .mockResolvedValueOnce([])
      .mockResolvedValueOnce([event({ objectClass: 'person' })])

    render(<DeviceEventHistorySection deviceId={DEVICE_ID} />)
    await waitFor(() => expect(list).toHaveBeenCalledTimes(1))

    act(() => {
      window.dispatchEvent(new CustomEvent(`reeve:deviceEvent:${DEVICE_ID}`, {
        detail: {
          deviceId: DEVICE_ID,
          eventType: 'camera.objectDetected',
          payload: { objectClass: 'person' },
          occurredAtUtc: new Date().toISOString(),
        },
      }))
    })

    expect(await screen.findByText('person')).toBeInTheDocument()
    expect(await screen.findByText(/^Recent events \(1\)/)).toBeInTheDocument()
    expect(list).toHaveBeenCalledTimes(2)
  })

  it('adds a live rotation with its channel label and steps without reading the history again', async () => {
    const list = vi.spyOn(apiClient.events, 'list').mockResolvedValue([event({ objectClass: 'person' })])

    render(
      <DeviceEventHistorySection
        deviceId={DEVICE_ID}
        device={{
          availabilityDescriptor: {
            deviceType: 'SceneController',
            capabilities: [{
              key: 'scenecontroller.channels',
              kind: CapabilityKind.Channel,
              controllable: false,
              isCritical: false,
              label: 'Buttons',
              channels: [{ number: 2, sourceId: null, label: 'Kitchen dial', controllable: false }],
            }],
          },
        }}
      />,
    )
    expect(await screen.findByText('person')).toBeInTheDocument()

    for (const steps of [3, -1]) {
      act(() => {
        window.dispatchEvent(new CustomEvent(`reeve:deviceEvent:${DEVICE_ID}`, {
          detail: {
            deviceId: DEVICE_ID,
            eventType: 'dial.rotated',
            payload: { buttonIndex: 2, steps },
            occurredAtUtc: new Date().toISOString(),
          },
        }))
      })
    }

    expect(await screen.findByText(/^Recent events \(3\)/)).toBeInTheDocument()
    expect(screen.getAllByText('Kitchen dial')).toHaveLength(2)
    expect(screen.getByText('+3')).toBeInTheDocument()
    expect(screen.getByText('-1')).toBeInTheDocument()
    expect(list).toHaveBeenCalledTimes(1)
  })

  it('reads the history once more after the dial has stopped, keeping the server\'s rows', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    const list = vi.spyOn(apiClient.events, 'list')
      .mockResolvedValueOnce([])
      .mockResolvedValue([event({ eventType: 'dial.rotated', buttonIndex: 0, steps: 5 })])
    render(<DeviceEventHistorySection deviceId={DEVICE_ID} />)
    await waitFor(() => expect(list).toHaveBeenCalledTimes(1))
    const rotate = () => act(() => {
      window.dispatchEvent(new CustomEvent(`reeve:deviceEvent:${DEVICE_ID}`, {
        detail: { deviceId: DEVICE_ID, eventType: 'dial.rotated', payload: { buttonIndex: 0, steps: 5 }, occurredAtUtc: new Date().toISOString() },
      }))
    })

    rotate()
    await act(() => vi.advanceTimersByTimeAsync(1500))
    rotate()
    await act(() => vi.advanceTimersByTimeAsync(1500))
    expect(list).toHaveBeenCalledTimes(1)
    await act(() => vi.advanceTimersByTimeAsync(600))

    expect(await screen.findByText('+5')).toBeInTheDocument()
    expect(list).toHaveBeenCalledTimes(2)
  })

  it('reads nothing after it is gone', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    const list = vi.spyOn(apiClient.events, 'list').mockResolvedValue([])
    const { unmount } = render(<DeviceEventHistorySection deviceId={DEVICE_ID} />)
    await waitFor(() => expect(list).toHaveBeenCalledTimes(1))

    act(() => {
      window.dispatchEvent(new CustomEvent(`reeve:deviceEvent:${DEVICE_ID}`, {
        detail: { deviceId: DEVICE_ID, eventType: 'dial.rotated', payload: { buttonIndex: 0, steps: 1 }, occurredAtUtc: new Date().toISOString() },
      }))
    })
    unmount()
    await act(() => vi.advanceTimersByTimeAsync(5000))

    expect(list).toHaveBeenCalledTimes(1)
  })

  it('ignores an event pushed for a different device', async () => {
    const list = vi.spyOn(apiClient.events, 'list').mockResolvedValue([])

    render(<DeviceEventHistorySection deviceId={DEVICE_ID} />)
    await waitFor(() => expect(list).toHaveBeenCalledTimes(1))

    act(() => {
      window.dispatchEvent(new CustomEvent('reeve:deviceEvent:44444444-4444-4444-8444-444444444444', {
        detail: { deviceId: '44444444-4444-4444-8444-444444444444' },
      }))
    })

    expect(list).toHaveBeenCalledTimes(1)
  })

  it('surfaces a failed read instead of passing it off as an empty history', async () => {
    vi.spyOn(apiClient.events, 'list').mockRejectedValue(new ApiError('Event store unavailable.', 500))

    render(<DeviceEventHistorySection deviceId={DEVICE_ID} />)

    expect(await screen.findByRole('alert')).toHaveTextContent('Event store unavailable.')
    expect(screen.getByText(/Recent events/)).toBeInTheDocument()
  })
})
