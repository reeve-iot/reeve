import { useEffect, useMemo } from 'react'
import { useQuery } from '@tanstack/react-query'
import { MapContainer, TileLayer, Marker, Popup, useMap, Circle, Polyline } from '../../../lib/map'
import 'leaflet/dist/leaflet.css'
import '../../../styles/leaflet-theme.css'
import L from 'leaflet'
import Box from '@mui/material/Box'
import type { MapWidget as MapWidgetType } from '../types'
import type { UserLocationResponse } from '../../../contracts/generated/home'
import { apiClient } from '../../../lib/api'
import { useAuthStore, useCanSeeHouseholdLocations } from '../../auth/authStore'
import { queryKeys } from '../../../lib/queryKeys'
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

function presenceDeviceKey(fix: UserLocationResponse): string {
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
  const currentUser = useAuthStore(state => state.user)
  const hasHomeManagePermission = currentUser?.permissions.includes('home.manage') ?? false
  const canSeeOthers = useCanSeeHouseholdLocations()
  const { isVisible } = useHiddenPresenceDevices(currentUser?.id)

  const { data: users } = useQuery({
    queryKey: queryKeys.users,
    queryFn: () => apiClient.admin.getUsers(),
    enabled: hasHomeManagePermission && widget.showLocations
  })

  const { data: locations } = useQuery({
    queryKey: ['locations', 'users', 'latest'],
    queryFn: () => apiClient.locations.getUsersLatest(),
    enabled: canSeeOthers && (widget.showLocations || widget.historyHours > 0),
    refetchInterval: 30000,
  })

  const userIds = [...new Set(locations?.map(l => l.userId) ?? [])].sort()

  const { data: myDeviceLocations } = useQuery({
    queryKey: queryKeys.locations.myDevicesLatest,
    queryFn: () => apiClient.locations.getMyDevicesLatest(),
    enabled: !canSeeOthers && widget.showLocations,
    refetchInterval: 30000,
  })

  const { data: geofences } = useQuery({
    queryKey: queryKeys.geofences,
    queryFn: () => apiClient.geofences.list(),
    enabled: widget.showGeofences,
  })

  const { data: locationHistories } = useQuery({
    queryKey: ['locations', 'history', userIds, widget.historyHours],
    queryFn: async () => {
      if (widget.historyHours === 0) return {}

      if (!canSeeOthers) {
        if (!currentUser?.id) return {}
        try {
          const history = await apiClient.locations.getMyHistory(widget.historyHours)
          return { [currentUser.id]: history }
        } catch {
          return { [currentUser.id]: [] }
        }
      }

      if (userIds.length === 0) return {}
      const entries = await Promise.all(
        userIds.map(async (userId) => {
          try {
            const history = await apiClient.locations.getUserHistory(userId, widget.historyHours)
            return [userId, history] as const
          } catch {
            return [userId, []] as const
          }
        })
      )
      return Object.fromEntries(entries)
    },
    enabled: widget.historyHours > 0 && (canSeeOthers ? !!locations : !!currentUser),
    refetchInterval: 60000,
  })

  const historyByDevice = useMemo(() => {
    const grouped = new Map<string, UserLocationResponse[]>()
    for (const fixes of Object.values(locationHistories ?? {})) {
      for (const fix of fixes as UserLocationResponse[]) {
        const key = presenceDeviceKey(fix)
        const bucket = grouped.get(key)
        if (bucket) bucket.push(fix)
        else grouped.set(key, [fix])
      }
    }
    return grouped
  }, [locationHistories])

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
        {widget.showLocations && canSeeOthers && locations?.filter((loc) => isVisible(presenceDeviceKey(loc))).map((loc) => {
          const displayName = users?.find(u => u.id === loc.userId)?.displayName ?? loc.userId
          return (
            <Marker key={presenceDeviceKey(loc)} position={[loc.latitude, loc.longitude]} icon={DEFAULT_MARKER_ICON}>
              <Popup>
                <strong>{loc.deviceLabel ?? displayName}</strong><br />
                Last seen: <Timestamp value={loc.recordedAtUtc} fallback="N/A" />
              </Popup>
            </Marker>
          )
        })}
        {widget.showLocations && !canSeeOthers
          && myDeviceLocations?.filter((loc) => isVisible(presenceDeviceKey(loc))).map((loc) => (
            <Marker key={presenceDeviceKey(loc)} position={[loc.latitude, loc.longitude]} icon={DEFAULT_MARKER_ICON}>
              <Popup>
                <strong>{loc.deviceLabel ?? currentUser?.displayName ?? loc.userId}</strong><br />
                Last seen: <Timestamp value={loc.recordedAtUtc} fallback="N/A" />
              </Popup>
            </Marker>
          ))}
      </MapContainer>
    </Box>
  )
}
