import Box from '@mui/material/Box'
import Chip from '@mui/material/Chip'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import type {
  WorkflowExecutionStateStatus,
  WorkflowExecutionSummaryResponse,
} from '../../../../contracts/automationContracts'
import { Timestamp } from '../../../../lib/Timestamp'

interface StateTimelineProps {
  execution: WorkflowExecutionSummaryResponse
}

function getStatusColor(status: WorkflowExecutionStateStatus): 'default' | 'primary' | 'success' | 'error' | 'warning' | 'info' {
  switch (status) {
    case 'Running':
      return 'primary'
    case 'Sleeping':
      return 'info'
    case 'Waiting':
      return 'warning'
    case 'Completed':
      return 'success'
    case 'Failed':
      return 'error'
    case 'Cancelled':
      return 'default'
    case 'Pending':
      return 'default'
    default:
      return 'default'
  }
}

export function StateTimeline({ execution }: StateTimelineProps) {
  const isTerminal =
    execution.status === 'Completed' ||
    execution.status === 'Failed' ||
    execution.status === 'Cancelled'

  return (
    <Box>
      <Typography variant="subtitle2" gutterBottom>
        Execution timeline
      </Typography>
      <Stack spacing={1}>
        <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
          <Typography variant="caption" color="textSecondary" sx={{ width: 180, flexShrink: 0 }}>
            <Timestamp value={execution.startedAtUtc} variant="precise" fallback="Not reported" />
          </Typography>
          <Chip label="Started" size="small" color="primary" variant="outlined" />
          {execution.triggerSource && (
            <Typography variant="caption" color="textSecondary">
              via {execution.triggerSource}
            </Typography>
          )}
        </Box>

        <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
          <Typography variant="caption" color="textSecondary" sx={{ width: 180, flexShrink: 0 }}>
            <Timestamp value={execution.lastTransitionUtc} variant="precise" fallback="Not reported" />
          </Typography>
          <Chip
            label={execution.status}
            size="small"
            color={getStatusColor(execution.status)}
          />
          {execution.currentBlockPath && execution.status !== 'Completed' && (
            <Typography variant="caption" color="textSecondary" sx={{ fontFamily: 'monospace' }}>
              {execution.currentBlockPath}
            </Typography>
          )}
        </Box>

        {execution.status === 'Sleeping' && execution.waitUntilUtc && (
          <Box sx={{ pl: 2 }}>
            <Typography variant="caption" color="textSecondary">
              Sleeping until <Timestamp value={execution.waitUntilUtc} variant="absolute" fallback="Not reported" />
            </Typography>
          </Box>
        )}

        {execution.status === 'Suspended' && (
          <Box sx={{ pl: 2 }}>
            <Typography variant="caption" color="textSecondary">
              Parked at <code>{execution.currentBlockPath}</code>, waiting for the engine to resume it
            </Typography>
          </Box>
        )}

        {isTerminal && execution.completedAtUtc && (
          <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
            <Typography variant="caption" color="textSecondary" sx={{ width: 180, flexShrink: 0 }}>
              <Timestamp value={execution.completedAtUtc} variant="precise" fallback="Not reported" />
            </Typography>
            <Chip
              label={execution.status === 'Cancelled' ? 'Cancelled' : execution.status === 'Failed' ? 'Failed' : 'Completed'}
              size="small"
              color={getStatusColor(execution.status)}
            />
          </Box>
        )}

        {execution.status === 'Failed' && execution.failureReason && (
          <Box sx={{ pl: 2, mt: 1 }}>
            <Typography variant="caption" color="errorText">
              Failure: {execution.failureReason}
            </Typography>
          </Box>
        )}
      </Stack>
    </Box>
  )
}
