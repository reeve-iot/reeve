import { useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Button from '@mui/material/Button'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogContentText from '@mui/material/DialogContentText'
import DialogTitle from '@mui/material/DialogTitle'
import Stack from '@mui/material/Stack'
import { apiClient } from '../../../lib/api'
import { workloadQueryKeys } from '../queryKeys'
import type { WorkloadForgetResponse } from '../../../contracts/generated/workloads'
import { errorMessage } from './deploymentErrors'

const FORGET_WARNING =
  'The platform stops tracking this workload and deletes its record. It does not remove anything: whatever is '
  + 'still running or stored on the environment side (the provider\'s containers or pods, volumes, restore claims, '
  + 'and the credentials if revoking them fails) is yours to clean up. Use this only when the teardown cannot finish.'

export interface WorkloadForgetActionProps {
  id: string
  workloadId: string
  canManage: boolean
  state: string
  onForgotten: (result: WorkloadForgetResponse) => void
}

export function WorkloadForgetAction({ id, workloadId, canManage, state, onForgotten }: WorkloadForgetActionProps) {
  const [confirming, setConfirming] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const availability = useQuery({
    queryKey: workloadQueryKeys.forgetAvailability(id),
    queryFn: ({ signal }) => apiClient.workloads.forgetAvailability(id, signal),
    enabled: canManage && state === 'Terminating',
  })

  const mutation = useMutation({
    mutationFn: () => apiClient.workloads.forget(id),
    onSuccess: (data) => {
      setConfirming(false)
      setError(null)
      onForgotten(data)
    },
    onError: (err) => {
      setConfirming(false)
      setError(errorMessage(err, 'The workload could not be forgotten.'))
    },
  })

  if (!canManage) return null
  if (state !== 'Terminating') return null
  if (availability.data && !availability.data.available && availability.data.reason) {
    return <Alert severity="info" data-testid="workload-forget-blocked">{availability.data.reason}</Alert>
  }
  if (!availability.data?.available) return null

  return (
    <Stack spacing={1}>
      <div>
        <Button
          variant="outlined"
          color="error"
          size="small"
          disabled={mutation.isPending}
          onClick={() => setConfirming(true)}
          data-testid="workload-forget-button"
        >
          Forget workload
        </Button>
      </div>

      {error ? (
        <Alert severity="error" role="alert" data-testid="workload-forget-error" onClose={() => setError(null)}>
          {error}
        </Alert>
      ) : null}

      <Dialog open={confirming} onClose={() => setConfirming(false)}>
        <DialogTitle>Forget workload {workloadId}?</DialogTitle>
        <DialogContent>
          <DialogContentText>{FORGET_WARNING}</DialogContentText>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setConfirming(false)}>Cancel</Button>
          <Button variant="contained" color="error" disabled={mutation.isPending} onClick={() => mutation.mutate()}>
            Forget workload
          </Button>
        </DialogActions>
      </Dialog>
    </Stack>
  )
}

