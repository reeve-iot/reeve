import { useEffect, useMemo, useRef, useState } from 'react'
import Box from '@mui/material/Box'
import Chip from '@mui/material/Chip'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { Circle, CircleMarker, MapContainer, Marker, TileLayer, Tooltip, useMap, useMapEvents } from '../../lib/map'
import 'leaflet/dist/leaflet.css'
import '../../styles/leaflet-theme.css'
import L from 'leaflet'
import { DEFAULT_MARKER_ICON } from '../location/leafletBase'
import { MapAutoSizer } from '../location/MapAutoSizer'
import type { GeofenceResponse } from '../../contracts/generated/home'
import { personMarkerCaption, type GeofenceMapPerson } from './presenceDevice'

const COLOR_SELECTED = '#1B4332'
const COLOR_NORMAL = '#C9A267'
const COLOR_DRAFT = '#B8862F'

const OSM_TILE_URL = 'https://tile.openstreetmap.org/{z}/{x}/{y}.png'
const OSM_ATTRIBUTION =
  '&copy; <a href="https://www.openstreetmap.org/copyright">OpenStreetMap</a> contributors'
const WORLD_CENTER: [number, number] = [20, 0]
const WORLD_ZOOM = 2

interface MapDraft {
  name: string
  latitude: number | null
  longitude: number | null
  radiusMeters: number | null
}

interface OverlayPoint {
  id: string
  name: string
  latitude: number
  longitude: number
  radiusMeters: number
  kind: 'saved' | 'draft'
}

const MAP_FIXED_HEIGHT = 420

interface GeofenceMapProps {
  geofences: GeofenceResponse[]
  selectedGeofenceId?: string | null
  draft?: MapDraft | null
  editableGeofenceId?: string | null
  onSelect?: (geofenceId: string) => void
  onPickLocation?: (location: { latitude: number; longitude: number }) => void
  onRadiusChange?: (radiusMeters: number) => void
  people?: GeofenceMapPerson[]
  height?: number | string
}

function round6(value: number): number {
  return Math.round(value * 1_000_000) / 1_000_000
}

function isFiniteCoord(value: number | null | undefined): value is number {
  return value != null && Number.isFinite(value)
}

function buildPoints(geofences: GeofenceResponse[], draft?: MapDraft | null): OverlayPoint[] {
  const savedPoints = geofences.map((geofence) => ({
    id: geofence.id,
    name: geofence.name,
    latitude: geofence.latitude,
    longitude: geofence.longitude,
    radiusMeters: geofence.radiusMeters,
    kind: 'saved' as const,
  }))

  if (
    !draft
    || draft.latitude === null
    || draft.longitude === null
    || Number.isNaN(draft.latitude)
    || Number.isNaN(draft.longitude)
  ) {
    return savedPoints
  }

  const radiusMeters =
    draft.radiusMeters === null || Number.isNaN(draft.radiusMeters) ? 0 : draft.radiusMeters

  return [
    ...savedPoints,
    {
      id: '__draft__',
      name: draft.name || 'Draft geofence',
      latitude: draft.latitude,
      longitude: draft.longitude,
      radiusMeters,
      kind: 'draft',
    },
  ]
}

function pointsBounds(points: OverlayPoint[], people: GeofenceMapPerson[] = []): L.LatLngBounds | null {
  if (points.length === 0 && people.length === 0) return null
  const corners: L.LatLngTuple[] = []
  for (const p of points) {
    const dLat = p.radiusMeters / 111_320
    const dLng = p.radiusMeters / (111_320 * Math.cos((p.latitude * Math.PI) / 180) || 1)
    corners.push([p.latitude - dLat, p.longitude - dLng], [p.latitude + dLat, p.longitude + dLng])
  }
  for (const person of people) {
    const pad = Math.max(person.accuracy ?? 0, 150)
    const dLat = pad / 111_320
    const dLng = pad / (111_320 * Math.cos((person.latitude * Math.PI) / 180) || 1)
    corners.push(
      [person.latitude - dLat, person.longitude - dLng],
      [person.latitude + dLat, person.longitude + dLng],
    )
  }
  return L.latLngBounds(corners)
}

function radiusHandleLatLng(point: OverlayPoint): L.LatLngTuple {
  const dLng = point.radiusMeters / (111_320 * Math.cos((point.latitude * Math.PI) / 180) || 1)
  return [point.latitude, point.longitude + dLng]
}

function FitToPoints({
  points,
  people,
  fitKey,
}: {
  points: OverlayPoint[]
  people: GeofenceMapPerson[]
  fitKey: string
}) {
  const map = useMap()
  const hasFramed = useRef(false)
  useEffect(() => {
    const bounds = pointsBounds(points, people)
    if (bounds) {
      hasFramed.current = true
      map.fitBounds(bounds, { padding: [48, 48], maxZoom: 16 })
    } else if (!hasFramed.current) {
      map.setView(WORLD_CENTER, WORLD_ZOOM)
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [fitKey])
  return null
}

function RecenterOnDraft({ lat, lng }: { lat: number | null; lng: number | null }) {
  const map = useMap()
  useEffect(() => {
    if (!isFiniteCoord(lat) || !isFiniteCoord(lng)) {
      return
    }
    if (!map.getBounds().contains([lat, lng])) {
      map.setView([lat, lng], map.getZoom())
    }
  }, [lat, lng, map])
  return null
}

function ClickToPlace({ onPick }: { onPick?: (l: { latitude: number; longitude: number }) => void }) {
  useMapEvents({
    click(event) {
      onPick?.({ latitude: round6(event.latlng.lat), longitude: round6(event.latlng.lng) })
    },
  })
  return null
}

function ZoomWatcher({ onZoom }: { onZoom: (zoom: number) => void }) {
  const map = useMap()
  useEffect(() => {
    onZoom(map.getZoom())
  })
  useMapEvents({
    zoomend() {
      onZoom(map.getZoom())
    },
  })
  return null
}

function handleIcon(color: string): L.DivIcon {
  return L.divIcon({
    className: '',
    html: `<div style="width:14px;height:14px;border-radius:50%;background:${color};border:2px solid #fff;box-shadow:0 1px 3px rgba(0,0,0,0.4);cursor:grab"></div>`,
    iconSize: [14, 14],
    iconAnchor: [7, 7],
  })
}

const DRAFT_HANDLE_ICON = handleIcon(COLOR_DRAFT)
const SELECTED_HANDLE_ICON = handleIcon(COLOR_SELECTED)

export function GeofenceMap({
  geofences,
  selectedGeofenceId,
  draft,
  editableGeofenceId,
  onSelect,
  onPickLocation,
  onRadiusChange,
  people,
  height = MAP_FIXED_HEIGHT,
}: GeofenceMapProps) {
  const isFluidHeight = typeof height !== 'number'
  const points = useMemo(() => buildPoints(geofences, draft), [draft, geofences])
  const [zoom, setZoom] = useState(WORLD_ZOOM)

  const peopleList = useMemo(() => people ?? [], [people])
  const initialBounds = useMemo(() => pointsBounds(points, peopleList), [points, peopleList])
  const fitKey = useMemo(
    () =>
      `${points.map((p) => p.id).sort().join(',')}|${selectedGeofenceId ?? ''}`
      + `|${peopleList.map((person) => person.deviceId).sort().join(',')}`,
    [points, selectedGeofenceId, peopleList],
  )

  const editablePoint = points.find((p) => p.id === editableGeofenceId)

  const isEditable = onPickLocation !== undefined || onRadiusChange !== undefined

  return (
    <Stack spacing={1.5} sx={isFluidHeight ? { height: '100%', minHeight: 0 } : undefined}>
      <Box
        role="region"
        aria-label={
          isEditable
            ? 'Geofence map — click to place a center, drag the handle to set the radius'
            : 'Map of the household'
        }
        sx={{
          position: 'relative',
          borderRadius: 3,
          overflow: 'hidden',
          border: '1px solid',
          borderColor: 'divider',
          cursor: onPickLocation ? 'crosshair' : undefined,
          '& .leaflet-container': { background: 'transparent' },
          ...(isFluidHeight ? { flex: 1, minHeight: 0 } : null),
        }}
      >
        <MapContainer
          {...(initialBounds
            ? { bounds: initialBounds, boundsOptions: { padding: [48, 48], maxZoom: 16 } }
            : { center: WORLD_CENTER, zoom: WORLD_ZOOM })}
          style={{ height, width: '100%' }}
          scrollWheelZoom
        >
          {isFluidHeight ? <MapAutoSizer /> : null}
          <TileLayer attribution={OSM_ATTRIBUTION} url={OSM_TILE_URL} />
          <FitToPoints points={points} people={peopleList} fitKey={fitKey} />
          <RecenterOnDraft lat={draft?.latitude ?? null} lng={draft?.longitude ?? null} />
          <ClickToPlace onPick={onPickLocation} />
          <ZoomWatcher onZoom={setZoom} />

          {points.map((point) => {
            const isSelected = point.id === selectedGeofenceId
            const color = point.kind === 'draft' ? COLOR_DRAFT : isSelected ? COLOR_SELECTED : COLOR_NORMAL
            const selectable = point.kind === 'saved' && onSelect !== undefined
            const center: L.LatLngTuple = [point.latitude, point.longitude]
            const select = selectable ? () => onSelect?.(point.id) : undefined
            return (
              <Circle
                key={point.id}
                center={center}
                radius={point.radiusMeters}
                pathOptions={{
                  color,
                  weight: isSelected ? 3 : 2,
                  fillColor: color,
                  fillOpacity: point.kind === 'draft' ? 0.2 : isSelected ? 0.24 : 0.18,
                }}
                eventHandlers={select ? { click: select } : undefined}
              >
                <CircleMarker
                  center={center}
                  radius={5}
                  pathOptions={{ color, fillColor: color, fillOpacity: 1, weight: 0 }}
                  eventHandlers={select ? { click: select } : undefined}
                >
                  <Tooltip permanent direction="top" offset={[0, -6]}>
                    {point.name}
                  </Tooltip>
                </CircleMarker>
              </Circle>
            )
          })}

          {editablePoint && onRadiusChange ? (
            <Marker
              position={radiusHandleLatLng(editablePoint)}
              icon={editablePoint.kind === 'draft' ? DRAFT_HANDLE_ICON : SELECTED_HANDLE_ICON}
              draggable
              eventHandlers={{
                drag(event) {
                  const center = L.latLng(editablePoint.latitude, editablePoint.longitude)
                  const meters = center.distanceTo((event.target as L.Marker).getLatLng())
                  onRadiusChange(Math.max(0.01, Math.round(meters * 10) / 10))
                },
              }}
            />
          ) : null}

          {peopleList.map((person) => (
            <Circle
              key={`${person.deviceId}-accuracy`}
              center={[person.latitude, person.longitude]}
              radius={person.accuracy ?? 0}
              pathOptions={{ color: COLOR_NORMAL, weight: 1, fillOpacity: 0.08 }}
            />
          ))}
          {peopleList.map((person) => (
            <Marker
              key={person.deviceId}
              position={[person.latitude, person.longitude]}
              icon={DEFAULT_MARKER_ICON}
            >
              <Tooltip permanent direction="top" offset={[0, -38]}>
                {personMarkerCaption(person)}
              </Tooltip>
            </Marker>
          ))}
        </MapContainer>

        <Stack
          direction="row"
          spacing={1}
          sx={{ position: 'absolute', left: 12, bottom: 12, zIndex: 1000, flexWrap: 'wrap' }}
        >
          <Chip label={`Zoom ${zoom}`} size="small" />
          {isEditable ? <Chip label={`${geofences.length} saved`} size="small" /> : null}
          {draft && draft.latitude !== null && draft.longitude !== null ? (
            <Chip label="Draft preview" size="small" color="warning" variant="outlined" />
          ) : null}
        </Stack>
      </Box>

      <Box sx={{ display: 'flex', justifyContent: 'space-between', gap: 2, flexWrap: 'wrap' }}>
        {isEditable ? (
          <Typography variant="caption" color="textSecondary">
            Click the map to place or move the current geofence center. Drag the handle to set its radius.
          </Typography>
        ) : (
          <span />
        )}
        <Typography variant="caption" color="textSecondary">
          Map data © OpenStreetMap contributors
        </Typography>
      </Box>
    </Stack>
  )
}
