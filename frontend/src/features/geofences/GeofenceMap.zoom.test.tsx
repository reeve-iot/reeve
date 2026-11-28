import { act, render, screen } from '@testing-library/react'
import { describe, expect, it } from 'vitest'

import { GeofenceMap } from './GeofenceMap'
import { leafletMockState } from '../../test/leafletMockState'

const GEOFENCE = {
  id: 'b1a7c6d4-0000-4000-8000-000000000001',
  name: 'dom',
  latitude: 55.111165,
  longitude: 18.110795,
  radiusMeters: 100,
}

function zoomChipText(): string | null {
  const chip = screen.queryByText(/^Zoom \d+$/)
  return chip ? chip.textContent : null
}

describe('GeofenceMap zoom chip', () => {
  it('reports the zoom the map moved to, not the one it started at', () => {
    const { rerender } = render(<GeofenceMap geofences={[]} />)
    expect(zoomChipText(), 'the empty map should sit at the world view').toBe('Zoom 2')

    rerender(<GeofenceMap geofences={[GEOFENCE] as never} />)

    expect(leafletMockState.mapZoom, 'the map did not move').toBe(16)
    expect(zoomChipText()).toBe('Zoom 16')
  })

  it('still tracks an ordinary user zoom, where the event does arrive', () => {
    render(<GeofenceMap geofences={[GEOFENCE] as never} />)

    act(() => {
      leafletMockState.mapZoom = 11
      leafletMockState.mapEventHandlers?.zoomend?.()
    })

    expect(zoomChipText()).toBe('Zoom 11')
  })
})
