import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Chip from '@mui/material/Chip'
import Stack from '@mui/material/Stack'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableHead from '@mui/material/TableHead'
import TableRow from '@mui/material/TableRow'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import type { MediaPlaneCameraRow, MediaPlaneStatusResponse } from '../../../contracts/generated/plugins'
import { MediaPlaneShell, NotDeployedNotice } from './shared'
import { OUR_PATH_PREFIX, formatBytes, isOurPath, splitMissingSettings } from './format'
import { Timestamp } from '../../../lib/Timestamp'

const SUBTITLE =
  'Every path the plane holds now, and the camera that owns it.'

const NOTHING_LIVE = 'No camera is publishing into the plane right now.'

function transcodingLabel(row: MediaPlaneCameraRow): string {
  if (!row.transcoded) {
    return '—'
  }

  return row.transcodeHardware ?? 'Software'
}

function CameraTable({ cameras }: { cameras: MediaPlaneCameraRow[] }) {
  return (
    <Box sx={{ overflowX: 'auto' }}>
      <Table size="small">
        <TableHead>
          <TableRow>
            <TableCell>Camera</TableCell>
            <TableCell>Codec</TableCell>
            <TableCell>Ready</TableCell>
            <TableCell align="right">Readers</TableCell>
            <TableCell align="right">In / Out</TableCell>
            <TableCell>Transcoding</TableCell>
          </TableRow>
        </TableHead>
        <TableBody>
          {cameras.map((row) => (
            <TableRow key={row.path} data-testid={`media-plane-camera-${row.path}`}>
              <TableCell>
                <Typography variant="body2" sx={{ fontWeight: 600 }}>{row.deviceName}</Typography>
                <Typography variant="caption" color="textSecondary" sx={{ fontFamily: 'monospace' }}>
                  {row.path}
                </Typography>
              </TableCell>
              <TableCell>{row.publishedVideoCodec ?? '—'}</TableCell>
              <TableCell>
                <Chip
                  size="small"
                  label={row.ready ? 'Ready' : 'Not ready'}
                  color={row.ready ? 'success' : 'default'}
                />
                {row.readySinceUtc !== null && (
                  <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
                    since <Timestamp value={row.readySinceUtc} variant="absolute" />
                  </Typography>
                )}
              </TableCell>
              <TableCell align="right">{row.readers}</TableCell>
              <TableCell align="right">
                {`${formatBytes(row.bytesReceived)} / ${formatBytes(row.bytesSent)}`}
              </TableCell>
              <TableCell>{transcodingLabel(row)}</TableCell>
            </TableRow>
          ))}
        </TableBody>
      </Table>
    </Box>
  )
}

function OrphanPaths({ paths }: { paths: string[] }) {
  return (
    <Card elevation={1} sx={{ borderRadius: 2 }}>
      <CardContent sx={{ p: 3 }}>
        <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
          Orphans
        </Typography>
        <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
          Paths no camera claims
        </Typography>
        <Typography variant="body2" color="textSecondary" sx={{ mb: 2 }}>
          Every path the plane is holding that no camera in this household resolves to. What happens next
          depends on who registered it, and the <code>{OUR_PATH_PREFIX}</code> prefix is the only thing
          that says.
        </Typography>
        <Stack spacing={1.5}>
          {paths.map((path) => (
            <Box key={path} data-testid={`media-plane-orphan-${path}`}>
              <Typography variant="body2" sx={{ fontFamily: 'monospace', wordBreak: 'break-all' }}>
                {path}
              </Typography>
              <Typography variant="caption" color="textSecondary">
                {isOurPath(path)
                  ? 'Registered by this backend for a camera that is gone. The hourly sweep drops it; nothing here needs doing.'
                  : 'Not this backend’s — the plane’s own paths and hand-written ones look like this. The sweep never removes it, so it stays until whoever wrote it takes it out.'}
              </Typography>
            </Box>
          ))}
        </Stack>
      </CardContent>
    </Card>
  )
}

function EmptyState({ status }: { status: MediaPlaneStatusResponse | undefined }) {
  if (status?.controlApiReachable === false) {
    return (
      <Alert severity="warning" role="alert" data-testid="media-plane-control-api-unreachable">
        <Typography variant="body2" sx={{ fontWeight: 600 }}>
          The media plane is deployed but did not answer
        </Typography>
        <Typography variant="body2" color="textSecondary">
          Nothing is listed because nothing answered, not because the plane is quiet. A control API that
          refuses this backend&apos;s credential answers 401, which reads here as no answer at all — check{' '}
          <code>Cameras:MediaPlane:Username</code> and <code>Cameras:MediaPlane:Password</code> against the
          plane&apos;s own Secret. The Health row on Overview says the same.
        </Typography>
      </Alert>
    )
  }

  if (status && !status.switches.webRtc.effective && !status.switches.fmp4.effective) {
    return (
      <Alert severity="info" role="status" data-testid="media-plane-rungs-switched-off">
        <Typography variant="body2" sx={{ fontWeight: 600 }}>
          Both live rungs are switched off
        </Typography>
        <Typography variant="body2" color="textSecondary">
          WebRTC and fMP4 are both off for this household, so no viewer asks the plane for a camera and
          nothing new is registered here. Integrations → Media plane → Overview holds the switches, and a
          rung the deployment never rendered reads as on and disabled there, with the reason under it.
        </Typography>
      </Alert>
    )
  }

  return <Typography variant="body2" color="textSecondary">{NOTHING_LIVE}</Typography>
}

export function MediaPlaneCamerasPage() {
  const camerasQuery = useQuery({
    queryKey: queryKeys.mediaPlane.cameras,
    queryFn: ({ signal }) => apiClient.mediaPlane.getCameras(signal),
    refetchInterval: 5000,
  })
  const statusQuery = useQuery({
    queryKey: queryKeys.mediaPlane.status,
    queryFn: ({ signal }) => apiClient.mediaPlane.getStatus(signal),
  })

  if (camerasQuery.error) {
    return (
      <MediaPlaneShell title="Cameras on the plane" subtitle={SUBTITLE}>
        <Alert severity="error" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>The camera list is unavailable</Typography>
          <Typography variant="body2" color="textSecondary">{camerasQuery.error.message}</Typography>
        </Alert>
      </MediaPlaneShell>
    )
  }

  const cameras = camerasQuery.data
  if (!cameras) {
    return (
      <MediaPlaneShell title="Cameras on the plane" subtitle={SUBTITLE}>
        <Typography variant="body2" color="textSecondary">Reading the plane&apos;s paths…</Typography>
      </MediaPlaneShell>
    )
  }

  const deployment = statusQuery.data?.deployment

  return (
    <MediaPlaneShell title="Cameras on the plane" subtitle={SUBTITLE}>
      <Card elevation={1} sx={{ borderRadius: 2 }}>
        <CardContent sx={{ p: 3 }}>
          <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
            Live paths
          </Typography>
          <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
            What each camera is carrying through the plane.
          </Typography>
          {deployment && !deployment.planeConfigured ? (
            <NotDeployedNotice
              component="The media plane"
              helmValue="cameras.mediaPlane.enabled: true"
              composeHint={<>start the <code>media-plane</code> profile and set <code>CAMERAS_MEDIA_PLANE_ENABLED=true</code>.</>}
              missingSettings={splitMissingSettings(deployment.missingSettings).plane}
            />
          ) : cameras.cameras.length === 0 ? (
            <EmptyState status={statusQuery.data} />
          ) : (
            <CameraTable cameras={cameras.cameras} />
          )}
        </CardContent>
      </Card>

      {cameras.orphanPaths.length > 0 && <OrphanPaths paths={cameras.orphanPaths} />}
    </MediaPlaneShell>
  )
}
