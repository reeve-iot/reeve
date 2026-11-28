import { describe, expect, it } from 'vitest'
import {
  COLOR_BRASS,
  COLOR_FOREST,
  MARKER_ICON_OPTIONS,
  OSM_ATTRIBUTION,
  OSM_TILE_URL,
  WORLD_CENTER,
  WORLD_ZOOM,
} from './leafletBase'

describe('leafletBase', () => {
  it('anchors the marker at its tip so the pin points at the coordinate', () => {
    const [width, height] = MARKER_ICON_OPTIONS.iconSize
    const [anchorX, anchorY] = MARKER_ICON_OPTIONS.iconAnchor

    expect([width, height]).toEqual([25, 41])
    expect(anchorX).toBe(Math.floor(width / 2))
    expect(anchorY).toBe(height)
  })

  it('sizes the shadow to match the pin', () => {
    expect(MARKER_ICON_OPTIONS.shadowSize).toEqual([41, 41])
  })

  it('exposes the OSM tile template with all three placeholders', () => {
    expect(OSM_TILE_URL).toContain('{z}')
    expect(OSM_TILE_URL).toContain('{x}')
    expect(OSM_TILE_URL).toContain('{y}')
    expect(OSM_ATTRIBUTION).toContain('OpenStreetMap')
  })

  it('exposes a world fallback view for a map with no point yet', () => {
    expect(WORLD_CENTER).toEqual([20, 0])
    expect(WORLD_ZOOM).toBe(2)
  })

  it('exposes the brand overlay colours as hex', () => {
    expect(COLOR_FOREST).toMatch(/^#[0-9A-F]{6}$/i)
    expect(COLOR_BRASS).toMatch(/^#[0-9A-F]{6}$/i)
  })
})
