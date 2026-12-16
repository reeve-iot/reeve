import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Chip from '@mui/material/Chip'
import Grid from '@mui/material/Grid'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { hasPermission, usePermissions } from '../../auth/authStore'
import { queryKeys } from '../../../lib/queryKeys'
import { getHealthTone, toneToChipColor } from '../../ui/statusTone'
import type { MediaPlaneStatusResponse } from '../../../contracts/generated/plugins'
import { MediaPlaneShell, MediaPlaneSwitchControls } from './shared'
import { MediaPlaneDeploymentCard } from './MediaPlaneDeployment'
import { ViewerConnectivityCard } from './ViewerConnectivityCard'

const STATUS_REFRESH_MS = 10_000

const SUBTITLE =
  'The shared media server every camera publishes into, and the remux behind it.'

function CodeList({ keys }: { keys: string[] }) {
  return (
    <>
      {keys.map((key, index) => (
        <Box component="span" key={key}>
          {index > 0 && ', '}
          <code>{key}</code>
        </Box>
      ))}
    </>
  )
}

function Figure({ label, value }: { label: string; value: string }) {
  return (
    <Box>
      <Typography variant="h6" sx={{ fontWeight: 700 }}>{value}</Typography>
      <Typography variant="caption" color="textSecondary">{label}</Typography>
    </Box>
  )
}

function IngestNotice({ deployment }: { deployment: MediaPlaneStatusResponse['deployment'] }) {
  if (!deployment.planeConfigured || deployment.servesIngest) {
    return null
  }

  return (
    <Alert severity="warning" role="alert" data-testid="media-plane-ingest-off">
      <Typography variant="body2" sx={{ fontWeight: 600 }}>
        Cameras the plane cannot dial, such as Matter cameras, stay dark through it
      </Typography>
      <Typography variant="body2" color="textSecondary">
        The plane pulls them from this backend, so the backend needs the address the plane reaches it on.
        {deployment.missingSettings.length > 0 ? (
          <>
            {' '}Set <CodeList keys={deployment.missingSettings} />. The Helm chart and the Compose files set it, so
            it is missing only from a deployment of your own.
          </>
        ) : null}
      </Typography>
    </Alert>
  )
}

function Deployment({ planeConfigured }: { planeConfigured: boolean | undefined }) {
  const permissions = usePermissions()
  if (hasPermission('integrations.manage', permissions)) {
    return <MediaPlaneDeploymentCard />
  }

  if (planeConfigured !== false) {
    return null
  }

  return (
    <Alert severity="info" data-testid="media-plane-not-deployed-viewer">
      <Typography variant="body2" sx={{ fontWeight: 600 }}>The media plane is not deployed</Typography>
      <Typography variant="body2" color="textSecondary">
        Viewers reach each camera through its plugin. A user who manages integrations deploys the plane on this tab.
      </Typography>
    </Alert>
  )
}

export function MediaPlaneOverviewPage() {
  const statusQuery = useQuery({
    queryKey: queryKeys.mediaPlane.status,
    queryFn: ({ signal }) => apiClient.mediaPlane.getStatus(signal),
    refetchInterval: STATUS_REFRESH_MS,
  })

  if (statusQuery.error) {
    return (
      <MediaPlaneShell title="Media plane overview" subtitle={SUBTITLE}>
        <Deployment planeConfigured={undefined} />
        <Alert severity="error" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Media plane status is unavailable</Typography>
          <Typography variant="body2" color="textSecondary">{statusQuery.error.message}</Typography>
        </Alert>
      </MediaPlaneShell>
    )
  }

  const status = statusQuery.data
  if (!status) {
    return (
      <MediaPlaneShell title="Media plane overview" subtitle={SUBTITLE}>
        <Deployment planeConfigured={undefined} />
        <Typography variant="body2" color="textSecondary">Reading the media plane status…</Typography>
      </MediaPlaneShell>
    )
  }

  const { deployment, aggregates, timeouts } = status
  const silent = [
    deployment.planeConfigured && !status.controlApiReachable ? 'the media plane' : null,
    deployment.remuxConfigured && !status.remuxReachable ? 'the remux' : null,
  ].filter((name): name is string => name !== null)

  return (
    <MediaPlaneShell title="Media plane overview" subtitle={SUBTITLE}>
      <Deployment planeConfigured={deployment.planeConfigured} />
      <IngestNotice deployment={deployment} />

      <Card elevation={1} sx={{ borderRadius: 2 }}>
        <CardContent sx={{ p: 3 }}>
          <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
            Health
          </Typography>
          <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
            Whether each component answered this backend on the last read.
          </Typography>
          <Stack direction="row" spacing={3} sx={{ flexWrap: 'wrap' }}>
            <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
              <Typography variant="body2" sx={{ fontWeight: 600 }}>Control API</Typography>
              <Chip
                size="small"
                label={status.controlApiReachable ? 'Reachable' : 'Unreachable'}
                color={toneToChipColor(getHealthTone(status.controlApiReachable ? 'Healthy' : 'Unhealthy'))}
              />
            </Stack>
            <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
              <Typography variant="body2" sx={{ fontWeight: 600 }}>Remux</Typography>
              <Chip
                size="small"
                label={status.remuxReachable ? 'Reachable' : 'Unreachable'}
                color={toneToChipColor(getHealthTone(status.remuxReachable ? 'Healthy' : 'Unhealthy'))}
              />
            </Stack>
          </Stack>
          {silent.length > 0 && (
            <Alert severity="warning" role="alert" sx={{ mt: 2 }}>
              <Typography variant="body2" sx={{ fontWeight: 600 }}>
                Deployed but not answering: {silent.join(' and ')}
              </Typography>
              <Typography variant="body2" color="textSecondary">
                The addresses and credentials are bound, so nothing here needs deploying — look at the
                process and the network path between it and this backend.
              </Typography>
            </Alert>
          )}
        </CardContent>
      </Card>

      <Card elevation={1} sx={{ borderRadius: 2 }}>
        <CardContent sx={{ p: 3 }}>
          <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
            Switches
          </Typography>
          <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
            Which rungs this household offers, for every camera the plane carries.
          </Typography>
          <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 2 }}>
            Switching a transport off stops it being offered to new viewers. Anyone already watching runs to
            the end of their session, and nothing is unregistered — the paths the plane and the remux already
            hold are left in place, so switching it back on serves the next viewer without a restart. With both
            live rungs off, the plane also lets go of the cameras it was dialling — a camera nobody is watching
            within seconds, and one someone is watching within about a minute of them stopping, because a
            camera is only ever released while nothing is reading it.
          </Typography>
          <MediaPlaneSwitchControls status={status} names={['webRtc', 'fmp4', 'transcoding']} />
        </CardContent>
      </Card>

      <Card elevation={1} sx={{ borderRadius: 2 }}>
        <CardContent sx={{ p: 3 }}>
          <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
            Activity
          </Typography>
          <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
            What the plane is carrying at this moment.
          </Typography>
          <Grid container spacing={2}>
            <Grid size={{ xs: 6, sm: 4, md: 2 }}>
              <Figure label="Registered paths" value={String(aggregates.registeredPaths)} />
            </Grid>
            <Grid size={{ xs: 6, sm: 4, md: 2 }}>
              <Figure label="WebRTC sessions" value={String(aggregates.webRtcSessions)} />
            </Grid>
            <Grid size={{ xs: 6, sm: 4, md: 2 }}>
              <Figure label="RTSP readers" value={String(aggregates.rtspReaders)} />
            </Grid>
            <Grid size={{ xs: 6, sm: 4, md: 2 }}>
              <Figure label="Transcoded streams" value={String(aggregates.transcodedStreams)} />
            </Grid>
            <Grid size={{ xs: 12, sm: 8, md: 4 }}>
              <Figure
                label="Ingest negotiations (this replica)"
                value={`${aggregates.ingestSessionsOnThisReplica} / ${aggregates.ingestCapacityOnThisReplica}`}
              />
            </Grid>
          </Grid>
          <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 2 }}>
            The ingest figure is counted in one backend process. On a multi-replica install every replica
            negotiates in its own memory, so the household total is higher than what is shown.
          </Typography>
        </CardContent>
      </Card>

      {status.viewerIce && (
        <ViewerConnectivityCard planeHasNoOffLanAddress={status.viewerIce.planeHasNoOffLanAddress} />
      )}

      <Card elevation={1} sx={{ borderRadius: 2 }}>
        <CardContent sx={{ p: 3 }}>
          <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
            Timeout ladder
          </Typography>
          <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
            The three deadlines one camera pull is nested inside.
          </Typography>
          <Grid container spacing={2}>
            <Grid size={{ xs: 12, sm: 4 }}>
              <Figure label="Plane read timeout" value={`${timeouts.planeReadTimeoutSeconds} s`} />
            </Grid>
            <Grid size={{ xs: 12, sm: 4 }}>
              <Figure label="Ingest negotiation budget" value={`${timeouts.ingestBudgetSeconds} s`} />
            </Grid>
            <Grid size={{ xs: 12, sm: 4 }}>
              <Figure label="Wait for the plane's WHEP verdict" value={`${timeouts.whepWaitSeconds} s`} />
            </Grid>
          </Grid>
          <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 2 }}>
            All three come from the plane's <code>readTimeout</code> parameter: the ingest budget is that less
            two seconds and the WHEP wait is that plus two, so the rungs cannot be moved apart.
          </Typography>
        </CardContent>
      </Card>
    </MediaPlaneShell>
  )
}
