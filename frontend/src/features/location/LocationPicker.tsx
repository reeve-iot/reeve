import { useEffect, useRef, useState } from 'react'
import { Circle, MapContainer, Marker, TileLayer, useMap, useMapEvents } from '../../lib/map'
import 'leaflet/dist/leaflet.css'
import '../../styles/leaflet-theme.css'
import L from 'leaflet'
import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'

import markerIcon2x from 'leaflet/dist/images/marker-icon-2x.png'
import markerIcon from 'leaflet/dist/images/marker-icon.png'
import markerShadow from 'leaflet/dist/images/marker-shadow.png'

import { AddressSearchField } from './AddressSearchField'

L.Icon.Default.mergeOptions({
  iconRetinaUrl: markerIcon2x,
  iconUrl: markerIcon,
  shadowUrl: markerShadow,
})

const DEFAULT_MARKER_ICON = L.icon({
  iconUrl: markerIcon,
  iconRetinaUrl: markerIcon2x,
  shadowUrl: markerShadow,
  iconSize: [25, 41],
  iconAnchor: [12, 41],
  popupAnchor: [1, -34],
  shadowSize: [41, 41],
})

const OSM_TILE_URL = 'https://tile.openstreetmap.org/{z}/{x}/{y}.png'
const OSM_ATTRIBUTION =
  '&copy; <a href="https://www.openstreetmap.org/copyright">OpenStreetMap</a> contributors'
const DEFAULT_ZOOM = 13
const WORLD_CENTER: [number, number] = [20, 0]
const WORLD_ZOOM = 2

export interface LatLng {
  latitude: number | null
  longitude: number | null
}

export interface LocationPickerProps {
  value: LatLng
  onChange: (next: { latitude: number; longitude: number }) => void
  showRadius?: boolean
  radiusMeters?: number | null
  defaultCenter?: { latitude: number; longitude: number }
  height?: number | string
  disableSearch?: boolean
  readOnly?: boolean
}

function round6(value: number): number {
  return Math.round(value * 1_000_000) / 1_000_000
}

function isFiniteCoord(value: number | null | undefined): value is number {
  return value != null && Number.isFinite(value)
}

function RecenterOnValue({ lat, lng }: { lat: number | null; lng: number | null }) {
  const map = useMap()
  const hasCenteredRef = useRef(false)
  useEffect(() => {
    if (!isFiniteCoord(lat) || !isFiniteCoord(lng)) {
      hasCenteredRef.current = false
      return
    }
    if (!hasCenteredRef.current) {
      map.setView([lat, lng], DEFAULT_ZOOM)
      hasCenteredRef.current = true
      return
    }
    if (!map.getBounds().contains([lat, lng])) {
      map.setView([lat, lng], map.getZoom())
    }
  }, [lat, lng, map])
  return null
}

function MapAutoSizer() {
  const map = useMap()
  useEffect(() => {
    const invalidate = () => map.invalidateSize()
    const t0 = window.setTimeout(invalidate, 0)
    const t1 = window.setTimeout(invalidate, 300)
    const container = map.getContainer()
    const observer =
      typeof ResizeObserver !== 'undefined' ? new ResizeObserver(() => invalidate()) : null
    observer?.observe(container)
    return () => {
      window.clearTimeout(t0)
      window.clearTimeout(t1)
      observer?.disconnect()
    }
  }, [map])
  return null
}

function ClickToPlace({ onPick }: { onPick: (latitude: number, longitude: number) => void }) {
  useMapEvents({
    click(event) {
      onPick(event.latlng.lat, event.latlng.lng)
    },
  })
  return null
}

export function LocationPicker({
  value,
  onChange,
  showRadius = false,
  radiusMeters = null,
  defaultCenter,
  height = 320,
  disableSearch = false,
  readOnly = false,
}: LocationPickerProps) {
  const markerPosition: [number, number] | null =
    isFiniteCoord(value.latitude) && isFiniteCoord(value.longitude)
      ? [value.latitude, value.longitude]
      : null

  const [initialView] = useState<{ center: [number, number]; zoom: number }>(() => {
    if (markerPosition) {
      return { center: markerPosition, zoom: DEFAULT_ZOOM }
    }
    if (defaultCenter && isFiniteCoord(defaultCenter.latitude) && isFiniteCoord(defaultCenter.longitude)) {
      return { center: [defaultCenter.latitude, defaultCenter.longitude], zoom: DEFAULT_ZOOM }
    }
    return { center: WORLD_CENTER, zoom: WORLD_ZOOM }
  })

  const showRadiusCircle =
    showRadius && markerPosition != null && isFiniteCoord(radiusMeters) && radiusMeters > 0

  function emit(latitude: number, longitude: number) {
    onChange({ latitude: round6(latitude), longitude: round6(longitude) })
  }

  return (
    <Box>
      {!disableSearch && !readOnly && (
        <AddressSearchField
          onSelect={(result) => emit(result.latitude, result.longitude)}
          sx={{ mb: 1.5 }}
        />
      )}

      <Box
        sx={{
          position: 'relative',
          height,
          minHeight: 240,
          borderRadius: 1,
          overflow: 'hidden',
          border: '1px solid',
          borderColor: 'divider',
        }}
        data-testid="location-picker-map"
      >
        <MapContainer
          center={initialView.center}
          zoom={initialView.zoom}
          scrollWheelZoom
          style={{ position: 'absolute', inset: 0 }}
        >
          <MapAutoSizer />
          <RecenterOnValue lat={value.latitude} lng={value.longitude} />
          {readOnly ? null : <ClickToPlace onPick={emit} />}
          <TileLayer attribution={OSM_ATTRIBUTION} url={OSM_TILE_URL} />
          {markerPosition && (
            <Marker
              position={markerPosition}
              icon={DEFAULT_MARKER_ICON}
              draggable={!readOnly}
              eventHandlers={{
                dragend(event) {
                  const latlng = (event.target as L.Marker).getLatLng()
                  emit(latlng.lat, latlng.lng)
                },
              }}
            />
          )}
          {showRadiusCircle && markerPosition && (
            <Circle
              center={markerPosition}
              radius={radiusMeters}
              pathOptions={{ color: '#1B4332', fillColor: '#1B4332', fillOpacity: 0.12 }}
            />
          )}
        </MapContainer>
      </Box>

      <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 0.5 }}>
        {readOnly
          ? 'Your home location is set by the deployment. '
          : 'Click the map or drag the marker to set your home location. '}
        Map data © OpenStreetMap contributors.
      </Typography>
    </Box>
  )
}
