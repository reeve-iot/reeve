import { render, screen, fireEvent } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import type { CameraNotificationMedia } from '../../../contracts/generated/automations'
import { CameraEventMedia } from './CameraEventMedia'
import { eventMediaUrl } from './eventMediaUrl'

const DEVICE = '6f4d2b10-0000-4000-8000-000000000001'
const DETECTION = '1755940123.456789-abc123'

const media = (kind: CameraNotificationMedia['kind']): CameraNotificationMedia =>
  ({ deviceId: DEVICE, eventId: DETECTION, kind })

describe('CameraEventMedia', () => {
  it('points a picture at the snapshot route for this detection', () => {
    render(<CameraEventMedia media={media('Snapshot')} />)

    expect(screen.getByTestId('camera-event-snapshot')).toHaveAttribute(
      'src', `/api/devices/${DEVICE}/camera/events/${DETECTION}/snapshot.jpg`)
  })

  it('points a player at the clip route when the notification asked for one', () => {
    render(<CameraEventMedia media={media('Clip')} />)

    expect(screen.getByTestId('camera-event-clip')).toHaveAttribute(
      'src', `/api/devices/${DEVICE}/camera/events/${DETECTION}/clip.mp4`)
  })

  it.each(['Snapshot', 'Clip'] as const)('shows nothing at all once the %s fails to load', kind => {
    const testId = kind === 'Clip' ? 'camera-event-clip' : 'camera-event-snapshot'
    render(<CameraEventMedia media={media(kind)} />)

    fireEvent.error(screen.getByTestId(testId))

    expect(screen.queryByTestId(testId)).not.toBeInTheDocument()
    expect(screen.queryByText(/expired|unavailable|error/i)).not.toBeInTheDocument()
  })

  it('escapes an event id rather than pasting it into the path', () => {
    expect(eventMediaUrl({ deviceId: DEVICE, eventId: 'a b/c', kind: 'Snapshot' }))
      .toBe(`/api/devices/${DEVICE}/camera/events/a%20b%2Fc/snapshot.jpg`)
  })
})
