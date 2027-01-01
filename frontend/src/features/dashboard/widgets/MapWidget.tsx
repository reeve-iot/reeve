import { useEffect, useMemo } from 'react'
import { MapContainer, TileLayer, Marker, Popup, useMap, Circle, Polyline } from '../../../lib/map'
import 'leaflet/dist/leaflet.css'
import '../../../styles/leaflet-theme.css'
import L from 'leaflet'
import Box from '@mui/material/Box'
import type { MapWidget as MapWidgetType } from '../types'
import type { LocationFix } from '../../widget-sdk/contract/questions'
import { useQuestion } from '../../widget-sdk/react/useQuestion'
import { useAuthStore } from '../../auth/authStore'
import { escapeAttribution } from './escapeAttribution'
import { useHiddenPresenceDevices } from '../../geofences/useHiddenPresenceDevices'

import markerIcon2x from 'leaflet/dist/images/marker-icon-2x.png'
import markerIcon from 'leaflet/dist/images/marker-icon.png'
import markerShadow from 'leaflet/dist/images/marker-shadow.png'
import { Timestamp } from '../../../lib/Timestamp'

L.Icon.Default.mergeOptions({
  iconRetinaUrl: markerIcon2x,
  iconUrl: markerIcon,
  shadowUrl: markerShadow,
});

const DEFAULT_MARKER_ICON = L.icon({
  iconUrl: markerIcon,
  iconRetinaUrl: markerIcon2x,
  shadowUrl: markerShadow,
  iconSize: [25, 41],
  iconAnchor: [12, 41],
  popupAnchor: [1, -34],
  shadowSize: [41, 41],
})

const GEOFENCE_COLOR = '#C9A267'
const HISTORY_POLYLINE_COLOR = '#1B4332'

const GEOFENCE_PATH_CLASS = 'map-widget-geofence'
const HISTORY_PATH_CLASS = 'map-widget-history'

function presenceDeviceKey(fix: LocationFix): string {
  return fix.logicalDeviceId ?? `${fix.userId}:${fix.deviceKind}:${fix.reporterLabel ?? ''}`
}
const DEFAULT_TILE_URL = 'https://tile.openstreetmap.org/{z}/{x}/{y}.png'
const DEFAULT_TILE_ATTRIBUTION = '&copy; <a href="https://www.openstreetmap.org/copyright">OpenStreetMap</a> contributors'

interface MapWidgetProps {
  widget: MapWidgetType
}

function MapUpdater({ center, zoom }: { center: [number, number]; zoom: number }) {
  const map = useMap()
  useEffect(() => {
    map.setView(center, zoom)
  }, [center, zoom, map])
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

export function MapWidget({ widget }: MapWidgetProps) {
  const userId = useAuthStore(state => state.user?.id)
  const { isVisible } = useHiddenPresenceDevices(userId)

  const { data: locations } = useQuestion(widget.showLocations ? { kind: 'locations' } : null, { refreshMs: 30000 })
  const { data: geofences } = useQuestion(widget.showGeofences ? { kind: 'geofences' } : null)
  const { data: trail } = useQuestion(
    widget.historyHours > 0 ? { kind: 'locationHistory', lastHours: widget.historyHours } : null,
    { refreshMs: 60000 },
  )

  const historyByDevice = useMemo(() => {
    const grouped = new Map<string, LocationFix[]>()
    for (const fix of trail ?? []) {
      const key = presenceDeviceKey(fix)
      const bucket = grouped.get(key)
      if (bucket) bucket.push(fix)
      else grouped.set(key, [fix])
    }
    return grouped
  }, [trail])

  const center: [number, number] = [widget.centerLat, widget.centerLng]

  return (
    <Box
      data-testid="map-widget-root"
      sx={{ position: 'relative', width: '100%', height: '100%', minHeight: 280, borderRadius: 1, overflow: 'hidden', border: '1px solid', borderColor: 'divider' }}
    >
      <MapContainer
        center={center}
        zoom={widget.zoom}
        scrollWheelZoom={false}
        style={{ position: 'absolute', inset: 0 }}
      >
        <MapUpdater center={center} zoom={widget.zoom} />
        <MapAutoSizer />
        <TileLayer
          attribution={widget.tileAttribution != null ? escapeAttribution(widget.tileAttribution) : DEFAULT_TILE_ATTRIBUTION}
          url={widget.tileUrl ?? DEFAULT_TILE_URL}
        />
        {widget.showGeofences && geofences?.map((geofence) => (
          <Circle
            key={geofence.id}
            center={[geofence.latitude, geofence.longitude]}
            radius={geofence.radiusMeters}
            className={GEOFENCE_PATH_CLASS}
            pathOptions={{ color: GEOFENCE_COLOR, fillColor: GEOFENCE_COLOR, fillOpacity: 0.15 }}
          >
            <Popup>{geofence.name}</Popup>
          </Circle>
        ))}
        {widget.historyHours > 0 && [...historyByDevice.entries()].filter(([deviceKey]) => isVisible(deviceKey)).map(([deviceKey, history]) => {
          if (history.length < 2) return null
          const positions: [number, number][] = history.map((loc) => [loc.latitude, loc.longitude])
          return (
            <Polyline
              key={deviceKey}
              positions={positions}
              className={HISTORY_PATH_CLASS}
              pathOptions={{ color: HISTORY_POLYLINE_COLOR, weight: 2, opacity: 0.7 }}
            />
          )
        })}
        {widget.showLocations && locations?.fixes.filter((loc) => isVisible(presenceDeviceKey(loc))).map((loc) => (
          <Marker key={presenceDeviceKey(loc)} position={[loc.latitude, loc.longitude]} icon={DEFAULT_MARKER_ICON}>
            <Popup>
              <strong>{loc.deviceLabel ?? loc.personName}</strong><br />
              Last seen: <Timestamp value={loc.recordedAtUtc} fallback="N/A" />
            </Popup>
          </Marker>
        ))}
      </MapContainer>
    </Box>
  )
}
