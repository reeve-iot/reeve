import { useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Grid from '@mui/material/Grid'
import Stack from '@mui/material/Stack'
import ToggleButton from '@mui/material/ToggleButton'
import ToggleButtonGroup from '@mui/material/ToggleButtonGroup'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import type { MediaPlaneViewerFailureShare } from '../../../contracts/generated/plugins'
import type { MediaPlaneViewerStatsWindow } from '../../../contracts/mediaPlaneContracts'
import { formatShare } from './format'

const WINDOW_LABELS: Record<MediaPlaneViewerStatsWindow, string> = {
  '24h': 'Last 24 hours',
  '30d': 'Last 30 days',
}

function Figure({ label, value, detail }: { label: string; value: string; detail?: string }) {
  return (
    <Box>
      <Typography variant="h6" sx={{ fontWeight: 700 }}>{value}</Typography>
      <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>{label}</Typography>
      {detail && <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>{detail}</Typography>}
    </Box>
  )
}

function failureDetail(figure: MediaPlaneViewerFailureShare): string | undefined {
  if (figure.answered === 0) {
    return 'Nothing answered in this window.'
  }
  const failures = `${figure.iceFailed} of ${figure.answered} answered: ${figure.fellBack} fell back to fMP4, ${figure.noFallback} had no fallback.`
  return figure.unreported > 0 ? `${failures} ${figure.unreported} never reported.` : failures
}

export function ViewerConnectivityCard({ planeHasNoOffLanAddress }: { planeHasNoOffLanAddress: boolean }) {
  const [selected, setSelected] = useState<MediaPlaneViewerStatsWindow>('24h')
  const statsQuery = useQuery({
    queryKey: queryKeys.mediaPlane.viewerStats(selected),
    queryFn: ({ signal }) => apiClient.mediaPlane.getViewerStats(selected, signal),
  })
  const stats = statsQuery.data

  return (
    <Card elevation={1} sx={{ borderRadius: 2 }} data-testid="media-plane-viewer-connectivity">
      <CardContent sx={{ p: 3 }}>
        <Stack direction="row" spacing={2} sx={{ alignItems: 'flex-start', justifyContent: 'space-between' }}>
          <Box>
            <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
              Viewer connectivity
            </Typography>
            <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
              How often viewers outside the home network fail to connect.
            </Typography>
          </Box>
          <ToggleButtonGroup
            size="small"
            exclusive
            value={selected}
            aria-label="Statistics window"
            onChange={(_event, next: MediaPlaneViewerStatsWindow | null) => {
              if (next) setSelected(next)
            }}
          >
            {(Object.keys(WINDOW_LABELS) as MediaPlaneViewerStatsWindow[]).map((name) => (
              <ToggleButton key={name} value={name}>{WINDOW_LABELS[name]}</ToggleButton>
            ))}
          </ToggleButtonGroup>
        </Stack>

        {planeHasNoOffLanAddress && (
          <Alert severity="warning" role="alert" sx={{ mb: 2 }} data-testid="media-plane-no-off-lan-address">
            <Typography variant="body2" sx={{ fontWeight: 600 }}>The media plane has no off-LAN address</Typography>
            <Typography variant="body2" color="textSecondary">
              The last five answered negotiations offered no address that a viewer outside the home network
              could reach.
            </Typography>
          </Alert>
        )}

        {statsQuery.error && (
          <Alert severity="error" role="alert">
            <Typography variant="body2" sx={{ fontWeight: 600 }}>Viewer statistics are unavailable</Typography>
            <Typography variant="body2" color="textSecondary">{statsQuery.error.message}</Typography>
          </Alert>
        )}
        {!statsQuery.error && !stats && (
          <Typography variant="body2" color="textSecondary">Reading viewer statistics…</Typography>
        )}

        {stats && (
          <>
            <Grid container spacing={2}>
              <Grid size={{ xs: 6, md: 3 }}>
                <Figure label="Negotiations" value={String(stats.negotiations)} />
              </Grid>
              <Grid size={{ xs: 6, md: 3 }}>
                <Figure label="Answered by the plane" value={String(stats.answered)} />
              </Grid>
              <Grid size={{ xs: 12, md: 3 }}>
                <Figure
                  label="ICE failures, viewers outside the home network"
                  value={formatShare(stats.outside.share)}
                  detail={failureDetail(stats.outside)}
                />
              </Grid>
              <Grid size={{ xs: 12, md: 3 }}>
                <Figure
                  label="ICE failures, viewers with no public address of their own"
                  value={formatShare(stats.noSrflx.share)}
                  detail={failureDetail(stats.noSrflx)}
                />
              </Grid>
            </Grid>
            <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 2 }}>
              A failure counts only if ICE never connected; one after it connected is not a path problem. The
              second figure covers viewers whose network blocks UDP or whose STUN servers are unreachable. They
              gather no address, so they cannot be placed inside or outside the home network.
            </Typography>
          </>
        )}
      </CardContent>
    </Card>
  )
}
