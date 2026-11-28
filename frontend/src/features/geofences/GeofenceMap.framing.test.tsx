import { render, screen } from '@testing-library/react'
import { beforeEach, describe, expect, it } from 'vitest'
import { GeofenceMap } from './GeofenceMap'
import { leafletMockState } from '../../test/leafletMockState'
import type { GeofenceMapPerson } from './presenceDevice'

const WORLD_ZOOM = 2
const FITTED_ZOOM = 16

const PERSON: GeofenceMapPerson = {
  deviceId: 'b1c2d3e4-0000-4000-8000-000000000001',
  deviceLabel: 'Felix — Pixel 8',
  userId: 'a3f9c2d1-0000-4000-8000-000000000001',
  displayName: 'Felix',
  latitude: 55.1111111,
  longitude: 18.111111,
  accuracy: 100,
  recordedAtUtc: '2026-08-03T08:21:54Z',
}

const zoom = () => Number(screen.getByText(/^Zoom /).textContent!.replace('Zoom ', ''))

describe('GeofenceMap framing', () => {
  beforeEach(() => {
    leafletMockState.mapZoom = WORLD_ZOOM
  })

  it('frames a freshly placed draft that has no radius yet', () => {
    render(
      <GeofenceMap
        geofences={[]}
        people={[]}
        draft={{ name: '', latitude: 55.1111, longitude: 18.1108, radiusMeters: null }}
      />,
    )

    expect(zoom()).toBe(FITTED_ZOOM)
  })

  it('still frames the draft once the form supplies its default radius', () => {
    render(
      <GeofenceMap
        geofences={[]}
        people={[]}
        draft={{ name: '', latitude: 55.1111, longitude: 18.1108, radiusMeters: 100 }}
      />,
    )

    expect(zoom()).toBe(FITTED_ZOOM)
  })

  it('opens at the world view when there is genuinely nothing to show', () => {
    render(<GeofenceMap geofences={[]} people={[]} draft={null} />)

    expect(zoom()).toBe(WORLD_ZOOM)
  })

  it('does not fly back out to the world when the roster empties', () => {
    const { rerender } = render(<GeofenceMap geofences={[]} people={[PERSON]} draft={null} />)
    expect(zoom()).toBe(FITTED_ZOOM)

    rerender(<GeofenceMap geofences={[]} people={[]} draft={null} />)

    expect(zoom()).toBe(FITTED_ZOOM)
  })

  it('does not fly out to the world when the last device is hidden', () => {
    const { rerender } = render(<GeofenceMap geofences={[]} people={[PERSON]} draft={null} />)
    expect(zoom()).toBe(FITTED_ZOOM)

    rerender(<GeofenceMap geofences={[]} people={[]} draft={null} />)

    expect(zoom()).toBe(FITTED_ZOOM)
  })
})
