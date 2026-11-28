export interface LeafletMockState {
  lastClick: ((event: { latlng: { lat: number; lng: number } }) => void) | null
  lastMarkerEventHandlers: Record<string, (event: unknown) => void> | null
  mapZoom: number
  mapEventHandlers: Record<string, (...args: unknown[]) => void> | null
}

export const DEFAULT_MOCK_ZOOM = 13

export const leafletMockState: LeafletMockState = {
  lastClick: null,
  lastMarkerEventHandlers: null,
  mapZoom: DEFAULT_MOCK_ZOOM,
  mapEventHandlers: null,
}

export function resetLeafletMockState() {
  leafletMockState.lastClick = null
  leafletMockState.lastMarkerEventHandlers = null
  leafletMockState.mapZoom = DEFAULT_MOCK_ZOOM
  leafletMockState.mapEventHandlers = null
}
