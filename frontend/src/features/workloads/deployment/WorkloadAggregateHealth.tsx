import Chip from '@mui/material/Chip'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { StatusPill } from '../../ui/StatusPill'
import { stateTone } from './workloadState'
import type { WorkloadPluginHealth } from '../../../contracts/generated/workloads'

export function WorkloadAggregateHealth({ health }: { health: WorkloadPluginHealth }) {
  return (
    <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap' }} useFlexGap>
      <Typography variant="subtitle2" color="textSecondary">
        Overall
      </Typography>
      {health.aggregateState ? (
        <span data-testid="workload-aggregate-state">
          <StatusPill tone={stateTone(health.aggregateState)}>{health.aggregateState}</StatusPill>
        </span>
      ) : (
        <Chip
          size="small"
          variant="outlined"
          label="No active workloads"
          data-testid="workload-aggregate-state"
        />
      )}
      {health.anySuspended ? (
        <span data-testid="workload-aggregate-suspended">
          <Chip size="small" variant="outlined" color="default" label="Suspended" />
        </span>
      ) : null}
    </Stack>
  )
}
