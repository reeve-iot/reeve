import Alert from '@mui/material/Alert'
import AlertTitle from '@mui/material/AlertTitle'
import Stack from '@mui/material/Stack'
import type { WorkloadFeatureDegradation, WorkloadFeatureWeight } from '../../../contracts/generated/workloads'

const weightTitles: Record<WorkloadFeatureWeight, string> = {
  security: 'Runs less isolated than declared',
  functional: 'Part of the workload does not run',
  performance: 'Runs with less capacity',
  none: 'Runs with a fallback',
}

export function WorkloadDegradations({
  workloadId,
  degradations,
}: {
  workloadId: string
  degradations: readonly WorkloadFeatureDegradation[]
}) {
  if (degradations.length === 0) return null
  return (
    <Stack spacing={1} data-testid={`workload-degradations-${workloadId}`}>
      {degradations.map((degradation) => (
        <Alert
          key={`${degradation.feature}:${degradation.reason}`}
          severity={degradation.weight === 'security' || degradation.weight === 'functional' ? 'warning' : 'info'}
          data-testid={`workload-degradation-${degradation.feature}`}
        >
          <AlertTitle>{weightTitles[degradation.weight]}</AlertTitle>
          {degradation.message}
        </Alert>
      ))}
    </Stack>
  )
}
