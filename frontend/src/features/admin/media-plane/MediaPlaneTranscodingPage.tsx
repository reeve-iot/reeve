import { useEffect, useRef } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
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
import type { MediaPlaneHardwareResponse, MediaPlaneStatusResponse } from '../../../contracts/generated/plugins'
import { MediaPlaneShell, MediaPlaneSwitchControls, NotDeployedNotice } from './shared'
import { splitMissingSettings } from './format'
import { Timestamp } from '../../../lib/Timestamp'

const SUBTITLE =
  'What the remux can encode with, and how much is being re-encoded now.'

const GPU_VALUES = 'cameras.mediaPlane.remux.gpu'

function isConfiguredReachable(hardware: MediaPlaneHardwareResponse): boolean {
  const configured = hardware.configuredEncoderHardware
  if (configured === null) {
    return true
  }

  return hardware.entries.some(
    (entry) => entry.available && entry.requestedAccelerator.toLowerCase() === configured.toLowerCase(),
  )
}

function ProbeTable({ hardware }: { hardware: MediaPlaneHardwareResponse }) {
  if (hardware.entries.length === 0) {
    return (
      <Typography variant="body2" color="textSecondary">
        The remux answered the probe and listed no encoder at all, which is what an image built without
        any accelerator support reports.
      </Typography>
    )
  }

  return (
    <Box sx={{ overflowX: 'auto' }}>
      <Table size="small">
        <TableHead>
          <TableRow>
            <TableCell>Codec</TableCell>
            <TableCell>Requested accelerator</TableCell>
            <TableCell>Verdict</TableCell>
          </TableRow>
        </TableHead>
        <TableBody>
          {hardware.entries.map((entry) => (
            <TableRow
              key={`${entry.codec}/${entry.requestedAccelerator}`}
              data-testid={`media-plane-probe-${entry.codec}-${entry.requestedAccelerator}`}
            >
              <TableCell>{entry.codec}</TableCell>
              <TableCell>{entry.requestedAccelerator}</TableCell>
              <TableCell>
                <Chip
                  size="small"
                  label={entry.available ? `Available (${entry.reportedName})` : 'Not reachable'}
                  color={entry.available ? 'success' : 'default'}
                />
              </TableCell>
            </TableRow>
          ))}
        </TableBody>
      </Table>
    </Box>
  )
}

function ConfiguredCard({
  hardware,
  onProbe,
  probing,
}: {
  hardware: MediaPlaneHardwareResponse
  onProbe: () => void
  probing: boolean
}) {
  const configured = hardware.configuredEncoderHardware

  return (
    <Card elevation={1} sx={{ borderRadius: 2 }}>
      <CardContent sx={{ p: 3 }}>
        <Stack direction="row" spacing={2} sx={{ justifyContent: 'space-between', alignItems: 'flex-start' }}>
          <Box>
            <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
              Encoder
            </Typography>
            <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
              {configured === null
                ? 'No accelerator configured — encodes run in software on the remux’s CPU budget'
                : `Configured for ${configured}`}
            </Typography>
          </Box>
          <Button variant="outlined" size="small" onClick={onProbe} disabled={probing}>
            {probing ? 'Probing…' : 'Probe again'}
          </Button>
        </Stack>
        <Typography variant="body2" color="textSecondary">
          Set by <code>{GPU_VALUES}</code> in the Helm chart: enabling it binds a card and names the
          accelerator. With it off every re-encode is a software one, on the CPU budget in{' '}
          <code>cameras.mediaPlane.remux.resources</code>. The Compose stack binds no card at all, so an
          installation running from it always reads as software here.
        </Typography>
        <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 2 }} data-testid="media-plane-probed-at">
          {hardware.remuxReachable
            ? <>Probed <Timestamp value={hardware.probedAtUtc} /> · <Timestamp value={hardware.probedAtUtc} variant="precise" /></>
            : 'No reading is held — this remux has not answered a probe.'}
        </Typography>
        <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
          Held rather than polled. Answering the probe runs ffmpeg once per pair on the media pod, so it
          is re-taken only when asked.
        </Typography>
      </CardContent>
    </Card>
  )
}

function ProbeCard({ hardware }: { hardware: MediaPlaneHardwareResponse }) {
  const configured = hardware.configuredEncoderHardware

  return (
    <Card elevation={1} sx={{ borderRadius: 2 }}>
      <CardContent sx={{ p: 3 }}>
        <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
          Probe
        </Typography>
        <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
          Which encoders the remux could actually reach.
        </Typography>
        {!hardware.remuxReachable ? (
          <Alert severity="warning" role="alert" data-testid="media-plane-probe-unreachable">
            <Typography variant="body2" sx={{ fontWeight: 600 }}>The remux did not answer the probe</Typography>
            <Typography variant="body2" color="textSecondary">
              Nothing below is known — this is not a report that no accelerator is available. Check the
              remux on the Overview tab first; a probe cannot be taken while it is silent.
            </Typography>
          </Alert>
        ) : (
          <Stack spacing={2}>
            {configured !== null && !isConfiguredReachable(hardware) && (
              <Alert severity="warning" role="alert" data-testid="media-plane-accelerator-missing">
                <Typography variant="body2" sx={{ fontWeight: 600 }}>
                  {`The deployment asked for ${configured} and the probe could not reach it`}
                </Typography>
                <Typography variant="body2" color="textSecondary">
                  Encodes fall back to software. The usual cause is a missing <code>{GPU_VALUES}.devicePath</code>{' '}
                  or <code>{GPU_VALUES}.renderGroupId</code> on the node this pod landed on — a device path
                  means nothing on a node that has no such device, and the group is what makes it readable.
                </Typography>
              </Alert>
            )}
            <ProbeTable hardware={hardware} />
          </Stack>
        )}
      </CardContent>
    </Card>
  )
}

function LoadCard({ status }: { status: MediaPlaneStatusResponse }) {
  return (
    <Card elevation={1} sx={{ borderRadius: 2 }}>
      <CardContent sx={{ p: 3 }}>
        <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
          Load
        </Typography>
        <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
          What is being re-encoded right now.
        </Typography>
        <Stack direction="row" spacing={4} sx={{ flexWrap: 'wrap', alignItems: 'flex-start' }}>
          <Box>
            <Typography variant="h6" sx={{ fontWeight: 700 }} data-testid="media-plane-transcoded-streams">
              {String(status.aggregates.transcodedStreams)}
            </Typography>
            <Typography variant="caption" color="textSecondary">Transcoded streams</Typography>
          </Box>
          <MediaPlaneSwitchControls status={status} names={['transcoding', 'forceTranscode']} />
        </Stack>
        <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 2 }}>
          Only the re-encodes are counted: a camera already sending H.264 is repackaged and costs almost
          nothing, so this is far smaller than the number of cameras being watched.
        </Typography>
        <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
          The same switch as the Overview tab. Off, a camera the rung&apos;s consumers cannot decode keeps
          the transports it already had rather than being handed a URL that answers no picture.
        </Typography>
      </CardContent>
    </Card>
  )
}

export function MediaPlaneTranscodingPage() {
  const queryClient = useQueryClient()
  const probeAbort = useRef<AbortController | null>(null)
  useEffect(() => () => probeAbort.current?.abort(), [])

  const statusQuery = useQuery({
    queryKey: queryKeys.mediaPlane.status,
    queryFn: ({ signal }) => apiClient.mediaPlane.getStatus(signal),
  })

  const hardwareQuery = useQuery({
    queryKey: queryKeys.mediaPlane.hardware,
    queryFn: ({ signal }) => apiClient.mediaPlane.getHardware(false, signal),
    staleTime: Infinity,
    refetchOnWindowFocus: false,
  })

  const reprobe = useMutation({
    mutationFn: () => {
      const controller = new AbortController()
      probeAbort.current = controller
      return apiClient.mediaPlane.getHardware(true, controller.signal)
    },
    onSuccess: (result) => queryClient.setQueryData(queryKeys.mediaPlane.hardware, result),
  })

  const deployment = statusQuery.data?.deployment
  if (deployment && !deployment.remuxConfigured) {
    return (
      <MediaPlaneShell title="Transcoding" subtitle={SUBTITLE}>
        <NotDeployedNotice
          component="The remux"
          helmValue="cameras.mediaPlane.remux.enabled: true"
          composeHint={<>the <code>media-plane</code> profile starts the remux container beside the plane.</>}
          missingSettings={splitMissingSettings(deployment.missingSettings).remux}
        />
      </MediaPlaneShell>
    )
  }

  if (hardwareQuery.error) {
    return (
      <MediaPlaneShell title="Transcoding" subtitle={SUBTITLE}>
        <Alert severity="error" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>The encoder probe is unavailable</Typography>
          <Typography variant="body2" color="textSecondary">{hardwareQuery.error.message}</Typography>
        </Alert>
      </MediaPlaneShell>
    )
  }

  const hardware = hardwareQuery.data
  if (!hardware) {
    return (
      <MediaPlaneShell title="Transcoding" subtitle={SUBTITLE}>
        <Typography variant="body2" color="textSecondary">Reading the encoder probe…</Typography>
      </MediaPlaneShell>
    )
  }

  return (
    <MediaPlaneShell title="Transcoding" subtitle={SUBTITLE}>
      <ConfiguredCard hardware={hardware} onProbe={() => reprobe.mutate()} probing={reprobe.isPending} />
      {reprobe.error && (
        <Alert severity="error" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>The re-probe failed</Typography>
          <Typography variant="body2" color="textSecondary">{reprobe.error.message}</Typography>
        </Alert>
      )}
      <ProbeCard hardware={hardware} />
      {statusQuery.data && <LoadCard status={statusQuery.data} />}
      {statusQuery.error && (
        <Alert severity="error" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>
            The transcoded-stream count is unavailable
          </Typography>
          <Typography variant="body2" color="textSecondary">{statusQuery.error.message}</Typography>
        </Alert>
      )}
    </MediaPlaneShell>
  )
}
