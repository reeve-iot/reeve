import { render, screen } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import { GeofenceMap } from './GeofenceMap'
import type { GeofenceMapPerson } from './presenceDevice'

const FILIP: GeofenceMapPerson = {
  deviceId: 'b1c2d3e4-0000-4000-8000-000000000001',
  deviceLabel: null,
  userId: 'a3f9c2d1-0000-4000-8000-000000000001',
  displayName: 'Felix',
  latitude: 55.1111111,
  longitude: 18.111111,
  accuracy: 100,
  recordedAtUtc: '2026-08-03T08:21:54Z',
}

const ALA: GeofenceMapPerson = {
  deviceId: 'b1c2d3e4-0000-4000-8000-000000000002',
  deviceLabel: null,
  userId: 'a3f9c2d1-0000-4000-8000-000000000002',
  displayName: 'Ala',
  latitude: 55.12,
  longitude: 18.17,
  accuracy: null,
  recordedAtUtc: '2026-08-03T08:00:00Z',
}

describe('GeofenceMap height', () => {
  it('fills the parent when handed a fluid height', () => {
    render(<GeofenceMap geofences={[]} people={[FILIP]} height="100%" />)
    expect(screen.getByTestId('map-container')).toHaveStyle({ height: '100%' })
  })

  it('does not describe editing to assistive tech when it cannot be edited', () => {
    const { rerender } = render(<GeofenceMap geofences={[]} people={[FILIP]} />)
    expect(screen.getByRole('region', { name: 'Map of the household' })).toBeInTheDocument()

    rerender(<GeofenceMap geofences={[]} people={[FILIP]} onPickLocation={() => {}} />)
    expect(screen.getByRole('region', { name: /click to place a center/i })).toBeInTheDocument()
  })
})

describe('GeofenceMap people overlay', () => {
  it('renders one marker per person at their coordinates', () => {
    render(<GeofenceMap geofences={[]} people={[FILIP]} />)

    const marker = screen.getByTestId('map-marker')
    expect(marker).toHaveAttribute('data-lat', '55.1111111')
    expect(marker).toHaveAttribute('data-lng', '18.111111')
  })

  it('labels each person by display name, not by id', () => {
    render(<GeofenceMap geofences={[]} people={[FILIP, ALA]} />)

    expect(screen.getByText('Felix')).toBeInTheDocument()
    expect(screen.getByText('Ala')).toBeInTheDocument()
    expect(screen.queryByText(FILIP.userId)).not.toBeInTheDocument()
  })

  it('draws one marker per person when several are sharing', () => {
    render(<GeofenceMap geofences={[]} people={[FILIP, ALA]} />)

    expect(screen.getAllByTestId('map-marker')).toHaveLength(2)
  })

  it('draws an accuracy circle sized to the reported accuracy', () => {
    render(<GeofenceMap geofences={[]} people={[FILIP]} />)

    const radii = screen.getAllByTestId('map-circle').map((c) => c.getAttribute('data-radius'))
    expect(radii).toContain('100')
  })

  it('renders no person markers when people is omitted', () => {
    render(<GeofenceMap geofences={[]} />)

    expect(screen.queryByTestId('map-marker')).not.toBeInTheDocument()
  })

  it('renders no person markers for an empty list', () => {
    render(<GeofenceMap geofences={[]} people={[]} />)

    expect(screen.queryByTestId('map-marker')).not.toBeInTheDocument()
  })
})

describe('GeofenceMap framing', () => {
  it('renders the person marker even with zero geofences', () => {
    render(<GeofenceMap geofences={[]} people={[FILIP]} />)

    expect(screen.getByTestId('map-marker')).toHaveAttribute('data-lat', '55.1111111')
  })

  it('pads a person with no accuracy so the fit is not a zero-size box', () => {
    render(<GeofenceMap geofences={[]} people={[ALA]} />)

    expect(screen.getByTestId('map-marker')).toHaveAttribute('data-lat', '55.12')
  })
})

describe('GeofenceMap with several devices per person', () => {
  const PIXEL_8: GeofenceMapPerson = {
    ...FILIP,
    deviceId: 'b1c2d3e4-0000-4000-8000-00000000000a',
    deviceLabel: 'Felix — Pixel 8',
  }

  const PIXEL_10: GeofenceMapPerson = {
    ...FILIP,
    deviceId: 'b1c2d3e4-0000-4000-8000-00000000000b',
    deviceLabel: 'Felix — Pixel 10',
    latitude: 55.13,
    longitude: 18.18,
  }

  it('draws one marker per device when a user carries two handsets', () => {
    render(<GeofenceMap geofences={[]} people={[PIXEL_8, PIXEL_10]} />)

    expect(screen.getAllByTestId('map-marker')).toHaveLength(2)
  })

  it('names the device in the marker caption', () => {
    render(<GeofenceMap geofences={[]} people={[PIXEL_8, PIXEL_10]} />)

    expect(screen.getByText('Felix — Pixel 8')).toBeInTheDocument()
    expect(screen.getByText('Felix — Pixel 10')).toBeInTheDocument()
  })

  it('falls back to the person name when the device is unnamed', () => {
    render(<GeofenceMap geofences={[]} people={[FILIP]} />)

    expect(screen.getByText('Felix')).toBeInTheDocument()
  })
})
