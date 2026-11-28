import { useEffect, useMemo } from 'react'
import { useQuery } from '@tanstack/react-query'
import { Circle, MapContainer, Marker, Polyline, TileLayer, useMap } from '../../../lib/map'
import 'leaflet/dist/leaflet.css'
import '../../../styles/leaflet-theme.css'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Chip from '@mui/material/Chip'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import {
  COLOR_BRASS,
  COLOR_FOREST,
  DEFAULT_MARKER_ICON,
  OSM_ATTRIBUTION,
  OSM_TILE_URL,
} from '../../location/leafletBase'
import { MapAutoSizer } from '../../location/MapAutoSizer'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/http'
import { queryKeys } from '../../../lib/queryKeys'
import type { UserLocationResponse } from '../../../contracts/generated/home'
import { Timestamp } from '../../../lib/Timestamp'

const FIX_POLL_MS = 30_000
const TRAIL_POLL_MS = 60_000
const TRAIL_HOURS = 6
const DETAIL_ZOOM = 15

export interface PresenceDeviceMapProps {
  locationSubject: { userId: string; deviceKind: string; reporterLabel: string | null }
  canSeeOtherUsers: boolean
  isOwnDevice: boolean
}

function statusOf(error: unknown): number | undefined {
  return error instanceof ApiError ? error.status : undefined
}

function Recenter({ center }: { center: [number, number] }) {
  const map = useMap()
  useEffect(() => {
    map.setView(center, DETAIL_ZOOM)
  }, [center, map])
  return null
}

export function PresenceDeviceMap({
  locationSubject,
  canSeeOtherUsers,
  isOwnDevice,
}: PresenceDeviceMapProps) {
  const { userId, deviceKind, reporterLabel } = locationSubject
  const useMeEndpoint = isOwnDevice || !canSeeOtherUsers

  const reporter = useMemo(() => ({ deviceKind, reporterLabel }), [deviceKind, reporterLabel])
  const reporterKey = `${deviceKind}:${reporterLabel ?? ''}`

  const fixQuery = useQuery<UserLocationResponse>({
    queryKey: useMeEndpoint
      ? [...queryKeys.locations.meLatest, reporterKey]
      : [...queryKeys.locations.userLatest(userId), reporterKey],
    queryFn: () =>
      useMeEndpoint
        ? apiClient.locations.getMeLatestForReporter(reporter)
        : apiClient.locations.getUserLatest(userId, reporter),
    refetchInterval: FIX_POLL_MS,
    retry: false,
  })

  const trailQuery = useQuery<UserLocationResponse[]>({
    queryKey: useMeEndpoint
      ? [...queryKeys.locations.myHistory(TRAIL_HOURS), reporterKey]
      : [...queryKeys.locations.userHistory(userId, TRAIL_HOURS), reporterKey],
    queryFn: () =>
      useMeEndpoint
        ? apiClient.locations.getMyHistory(TRAIL_HOURS, reporter)
        : apiClient.locations.getUserHistory(userId, TRAIL_HOURS, reporter),
    enabled: fixQuery.isSuccess,
    refetchInterval: TRAIL_POLL_MS,
    retry: false,
  })

  const trail = useMemo(() => {
    const at = (value: string | null) => (value ? new Date(value).getTime() : 0)
    return (trailQuery.data ?? [])
      .slice()
      .sort((a, b) => at(a.recordedAtUtc) - at(b.recordedAtUtc))
      .map((point) => [point.latitude, point.longitude] as [number, number])
  }, [trailQuery.data])

  const status = statusOf(fixQuery.error)

  if (status === 403) {
    return (
      <Alert severity="info" variant="outlined">
        You do not have permission to see this location.
      </Alert>
    )
  }

  if (status === 404) {
    return (
      <Alert severity="info" variant="outlined">
        This phone has not shared a location yet. It will appear here after the first report.
      </Alert>
    )
  }

  if (fixQuery.error) {
    return (
      <Alert severity="warning" variant="outlined">
        {(fixQuery.error as Error).message}
      </Alert>
    )
  }

  const fix = fixQuery.data
  if (!fix) {
    return null
  }

  const center: [number, number] = [fix.latitude, fix.longitude]

  return (
    <Stack spacing={1.5}>
      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
        <Typography variant="body2" color="textSecondary">
          {fix.recordedAtUtc ? <>Last reported <Timestamp value={fix.recordedAtUtc} /></> : 'Last reported at an unknown time'}
        </Typography>
        {fix.accuracy != null ? (
          <Chip size="small" label={`±${Math.round(fix.accuracy)} m`} variant="outlined" />
        ) : null}
      </Stack>

      <Box sx={{ height: 360, borderRadius: 2, overflow: 'hidden' }}>
        <MapContainer center={center} zoom={DETAIL_ZOOM} style={{ height: '100%', width: '100%' }}>
          <TileLayer url={OSM_TILE_URL} attribution={OSM_ATTRIBUTION} />
          <MapAutoSizer />
          <Recenter center={center} />
          {trail.length > 1 ? <Polyline positions={trail} pathOptions={{ color: COLOR_FOREST, weight: 3 }} /> : null}
          {fix.accuracy != null ? (
            <Circle
              center={center}
              radius={fix.accuracy}
              pathOptions={{ color: COLOR_BRASS, weight: 1, fillOpacity: 0.08 }}
            />
          ) : null}
          <Marker position={center} icon={DEFAULT_MARKER_ICON} />
        </MapContainer>
      </Box>
    </Stack>
  )
}
