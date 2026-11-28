import { useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { workloadQueryKeys } from '../queryKeys'
import { CopyableSnippet } from '../wizard/CopyableSnippet'
import type { WorkloadTokenRotateResponse } from '../../../contracts/generated/workloads'
import type { WorkloadProvider } from '../../../contracts/workloadProvider'
import { UPDATE_IN_PROGRESS_MESSAGE, asCommandConflict, errorMessage } from './deploymentErrors'

export function WorkloadTokenRotatePanel({
  id,
  provider,
  canManage,
}: {
  id: string
  provider: WorkloadProvider | null
  canManage: boolean
}) {
  const queryClient = useQueryClient()
  const [rotated, setRotated] = useState<WorkloadTokenRotateResponse | null>(null)
  const [error, setError] = useState<string | null>(null)

  const mutation = useMutation({
    mutationFn: () => apiClient.workloads.rotateToken(id),
    onSuccess: (result) => {
      setError(null)
      setRotated(result)
      void queryClient.invalidateQueries({ queryKey: workloadQueryKeys.detail(id) })
    },
    onError: (err) => {
      setError(asCommandConflict(err) ? UPDATE_IN_PROGRESS_MESSAGE : errorMessage(err, 'Token rotation failed.'))
    },
  })

  if (!canManage) return null

  const isManual = provider === 'manual'

  return (
    <Box data-testid={`workload-token-rotate-${id}`}>
      <Stack direction="row" spacing={2} sx={{ alignItems: 'center' }}>
        <Typography variant="subtitle2" color="textSecondary">
          Gateway token
        </Typography>
        <Button
          variant="outlined"
          size="small"
          onClick={() => mutation.mutate()}
          disabled={mutation.isPending}
          data-testid="workload-token-rotate-button"
        >
          {mutation.isPending ? 'Rotating…' : 'Rotate token'}
        </Button>
      </Stack>

      {error ? (
        <Alert severity="error" sx={{ mt: 1 }} data-testid="workload-token-rotate-error">
          {error}
        </Alert>
      ) : null}

      {rotated ? (
        <Box sx={{ mt: 1 }} data-testid="workload-token-rotate-result">
          <Alert severity="success">
            Token rotated. Copy it now — it is shown only once.
          </Alert>
          <CopyableSnippet text={rotated.rawToken} label="Copy the new token" />
          {isManual ? (
            <Alert severity="warning" sx={{ mt: 1 }} data-testid="workload-token-rerender-guidance">
              This workload runs in manual mode: the deployment artifact you applied still embeds the OLD
              token. Re-render the artifact (below) and re-apply it so the gateway accepts the new token.
            </Alert>
          ) : null}
        </Box>
      ) : null}
    </Box>
  )
}
