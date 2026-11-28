import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { Timestamp } from '../../../lib/Timestamp'
import { formatTimestamp } from '../../../lib/formatDate'
import { StatusPill } from '../../ui/StatusPill'

const ACTIVE_RUNS_REFRESH_MS = 15_000

function activeRunActivity(status: string): string | null {
  switch (status) {
    case 'Pending':
      return 'Queued'
    case 'Sleeping':
    case 'Waiting':
    case 'Suspended':
      return 'Waiting'
    default:
      return null
  }
}

interface ActiveRunsPanelProps {
  workflowId: string
}

export function ActiveRunsPanel({ workflowId }: ActiveRunsPanelProps) {
  const queryClient = useQueryClient()
  const runsQuery = useQuery({
    queryKey: queryKeys.workflowActiveRuns(workflowId),
    queryFn: ({ signal }) => apiClient.workflows.activeRuns(workflowId, signal),
    refetchInterval: ACTIVE_RUNS_REFRESH_MS,
  })
  const cancelMutation = useMutation({
    mutationFn: (executionId: string) => apiClient.workflows.cancelRun(workflowId, executionId),
    onSettled: () =>
      Promise.all([
        queryClient.invalidateQueries({ queryKey: queryKeys.workflowActiveRuns(workflowId) }),
        queryClient.invalidateQueries({ queryKey: queryKeys.workflowExecutions(workflowId) }),
      ]),
  })

  if (runsQuery.isError) {
    return <Alert severity="error">Could not load the runs in progress: {runsQuery.error.message}</Alert>
  }

  const runs = runsQuery.data?.runs ?? []
  if (runs.length === 0) return null

  return (
    <Paper variant="outlined" sx={{ p: 2 }} aria-label="Runs in progress" role="region">
      <Typography variant="subtitle2" sx={{ mb: 1 }}>Runs in progress</Typography>
      <Typography variant="body2" color="textSecondary" sx={{ mb: 1.5 }}>
        A run that waits or loops keeps the workflow from being deleted until it ends or is cancelled. A cancelled run
        stops at its next step.
      </Typography>
      {cancelMutation.isError && (
        <Alert severity="error" sx={{ mb: 1.5 }}>{cancelMutation.error.message}</Alert>
      )}
      <Stack spacing={1}>
        {runs.map((run) => {
          const activity = activeRunActivity(run.status)
          return (
          <Box key={run.executionId} sx={{ display: 'flex', alignItems: 'center', gap: 1.5, flexWrap: 'wrap' }}>
            <StatusPill tone="info">Running</StatusPill>
            <Typography variant="body2" sx={{ flex: 1, minWidth: 0 }}>
              {activity && <>{activity} · </>}
              Started <Timestamp value={run.startedAtUtc} fallback="at an unknown time" />
            </Typography>
            <Button
              size="small"
              color="error"
              variant="outlined"
              disabled={cancelMutation.isPending && cancelMutation.variables === run.executionId}
              aria-label={`Cancel the run started ${formatTimestamp(run.startedAtUtc)}`}
              onClick={() => cancelMutation.mutate(run.executionId)}
            >
              Cancel run
            </Button>
          </Box>
          )
        })}
      </Stack>
      {runsQuery.data?.moreRunning && (
        <Typography variant="body2" color="textSecondary" sx={{ mt: 1.5 }}>
          Only the {runs.length} newest runs are listed; more are running. Cancelled runs make room for the rest.
        </Typography>
      )}
    </Paper>
  )
}
