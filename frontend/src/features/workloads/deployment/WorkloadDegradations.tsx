import Alert from '@mui/material/Alert'
import AlertTitle from '@mui/material/AlertTitle'
import Stack from '@mui/material/Stack'
import type { WorkloadFeatureDegradation, WorkloadFeatureWeight } from '../../../contracts/generated/workloads'
import { adjustedAutomaticallyNote, isCalmDegradationWeight } from './degradationText'

const weightTitles: Record<WorkloadFeatureWeight, string> = {
  security: 'Runs less isolated than declared',
  functional: 'Part of the workload does not run',
  performance: 'Runs differently on this provider',
  none: 'Runs differently on this provider',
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
      {degradations.map((degradation, index) => {
        const calm = isCalmDegradationWeight(degradation.weight)
        return (
          <Alert
            key={`${index}:${degradation.feature}:${degradation.reason}`}
            severity={calm ? 'info' : 'warning'}
            role={calm ? 'status' : 'alert'}
            data-testid={`workload-degradation-${index}-${degradation.feature}`}
          >
            <AlertTitle>{weightTitles[degradation.weight]}</AlertTitle>
            {degradation.message}
            {calm && <div>{adjustedAutomaticallyNote}</div>}
          </Alert>
        )
      })}
    </Stack>
  )
}
