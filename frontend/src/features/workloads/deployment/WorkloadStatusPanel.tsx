import { useQuery } from '@tanstack/react-query'
import Box from '@mui/material/Box'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { StatusPill } from '../../ui/StatusPill'
import { getHealthTone } from '../../ui/statusTone'
import { apiClient } from '../../../lib/api'
import { workloadQueryKeys } from '../queryKeys'
import { Timestamp } from '../../../lib/Timestamp'
import type { WorkloadEvent, WorkloadStatusSnapshot } from '../../../contracts/generated/workloads'

const MAX_RENDERED_EVENTS = 20

function providerStatus(status: WorkloadStatusSnapshot, id: string, isDockerScoped: boolean) {
  return (
    <Stack spacing={0.5}>
      <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
        <StatusPill tone={getHealthTone(status.phase)}>{status.phase}</StatusPill>
        {!status.providerReady ? (
          <Typography variant="caption" color="textSecondary">
            not ready
          </Typography>
        ) : null}
        {status.restartCount > 0 ? (
          <Typography variant="caption" color="textSecondary">
            {status.restartCount} restart(s)
          </Typography>
        ) : null}
      </Stack>
      {status.message ? (
        <Typography variant="body2" color="textSecondary">
          {status.message}
        </Typography>
      ) : null}
      {status.observedImage ? (
        <Typography variant="caption" color="textSecondary" sx={{ wordBreak: 'break-all' }}>
          Image: {status.observedImage}
        </Typography>
      ) : null}
      {isDockerScoped ? (
        <Typography
          variant="caption"
          color="textSecondary"
          data-testid={`workload-docker-reachability-${id}`}
        >
          Reeve talks to this workload directly — you do not need to. On the Docker runtime it stays on
          the container network with no port published to this machine, which is why there is no port
          setting to configure.
        </Typography>
      ) : null}
    </Stack>
  )
}

function recentEvents(events: WorkloadEvent[], id: string) {
  return (
    <Box sx={{ mt: 1.5 }} data-testid={`workload-events-${id}`}>
      <Typography variant="subtitle2" color="textSecondary" gutterBottom>
        Recent events
      </Typography>
      {events.length > 0 ? (
        <Stack spacing={0.75}>
          {events.slice(0, MAX_RENDERED_EVENTS).map((event, index) => (
            <Stack
              key={index}
              direction="row"
              spacing={1}
              data-testid="workload-event"
              sx={{ alignItems: 'baseline', flexWrap: 'wrap' }}
              useFlexGap
            >
              <Chip
                size="small"
                variant="outlined"
                color={event.type === 'Warning' ? 'warning' : 'default'}
                label={event.reason || event.type}
              />
              <Typography variant="body2" sx={{ flexGrow: 1, minWidth: 0, wordBreak: 'break-word' }}>
                {event.message}
              </Typography>
              <Typography variant="caption" color="textSecondary">
                <Timestamp value={event.timestampUtc} fallback="never" />
              </Typography>
            </Stack>
          ))}
        </Stack>
      ) : (
        <Typography variant="body2" color="textSecondary">
          No recent provider events.
        </Typography>
      )}
    </Box>
  )
}

export function WorkloadStatusPanel({ id }: { id: string }) {
  const detailQuery = useQuery({
    queryKey: workloadQueryKeys.detail(id),
    queryFn: ({ signal }) => apiClient.workloads.detail(id, signal),
  })

  const status = detailQuery.data?.status
  const events = detailQuery.data?.recentEvents ?? []
  const isDockerScoped = detailQuery.data?.instance?.provider === 'docker'

  return (
    <Box data-testid={`workload-status-panel-${id}`}>
      <Typography variant="subtitle2" color="textSecondary" gutterBottom>
        Provider status
      </Typography>
      {detailQuery.isLoading ? (
        <CircularProgress size={16} />
      ) : status ? (
        providerStatus(status, id, isDockerScoped)
      ) : (
        <Typography variant="body2" color="textSecondary">
          No live provider status is available — the workload is not managed by a resolvable runtime
          provider (manual mode or no provider registered).
        </Typography>
      )}

      {!detailQuery.isLoading ? recentEvents(events, id) : null}
    </Box>
  )
}
