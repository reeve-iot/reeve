import { useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import FormControlLabel from '@mui/material/FormControlLabel'
import Switch from '@mui/material/Switch'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { CAPABILITY_SWITCHED_OFF_TITLE } from '../../../components/CapabilitySwitchedOffNotice'
import { useIsCapabilityOn } from '../../auth/authStore'
import { workloadQueryKeys } from '../queryKeys'
import { UPDATE_IN_PROGRESS_MESSAGE, asCommandConflict, errorMessage } from './deploymentErrors'

export function WorkloadObserveOnlyToggle({
  id,
  observeOnly,
  canManage,
}: {
  id: string
  observeOnly: boolean
  canManage: boolean
}) {
  const queryClient = useQueryClient()
  const operationsOn = useIsCapabilityOn('workloadOperations')
  const [error, setError] = useState<string | null>(null)

  const mutation = useMutation({
    mutationFn: (next: boolean) => apiClient.workloads.setObserveOnly(id, next),
    onSuccess: () => {
      setError(null)
      void queryClient.invalidateQueries({ queryKey: workloadQueryKeys.all })
    },
    onError: (err) => {
      setError(asCommandConflict(err) ? UPDATE_IN_PROGRESS_MESSAGE : errorMessage(err, 'The command failed.'))
    },
  })

  if (!canManage) return null

  return (
    <Box>
      <Typography variant="subtitle2" color="textSecondary" gutterBottom>
        Monitoring / management
      </Typography>
      <FormControlLabel
        control={
          <Switch
            checked={observeOnly}
            disabled={mutation.isPending || !operationsOn}
            title={operationsOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
            onChange={(e) => {
              setError(null)
              mutation.mutate(e.target.checked)
            }}
            data-testid="workload-observe-only-toggle"
          />
        }
        label="Observe only (do not correct drift)"
      />
      <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
        {observeOnly
          ? 'Reeve is observing only — drift is not corrected for this workload. The workload keeps running (this does NOT stop it, unlike Pause); Reeve just stops applying the desired state until you turn this off.'
          : 'When on, Reeve stops correcting drift for this workload but does NOT stop it (unlike Pause) — the container keeps running while Reeve pauses management of it.'}
      </Typography>

      {error ? (
        <Alert
          severity="error"
          role="alert"
          data-testid="workload-observe-only-error"
          onClose={() => setError(null)}
          sx={{ mt: 1 }}
        >
          {error}
        </Alert>
      ) : null}
    </Box>
  )
}
