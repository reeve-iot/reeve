import { useMutation, useQuery } from '@tanstack/react-query'
import { useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Button from '@mui/material/Button'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { workloadQueryKeys } from '../queryKeys'
import { CAPABILITY_SWITCHED_OFF_TITLE } from '../../../components/CapabilitySwitchedOffNotice'
import { useIsCapabilityOn } from '../../auth/authStore'

export function WorkloadReferenceRolloutPrompt({ instanceId }: { instanceId: string }) {
  const key = ['workload-reference-rollouts', instanceId]
  const queryClient = useQueryClient()
  const operationsOn = useIsCapabilityOn('workloadOperations')
  const query = useQuery({
    queryKey: key,
    queryFn: ({ signal }) => apiClient.workloads.pendingSecretReferences(instanceId, signal),
    retry: false,
  })
  const approve = useMutation({
    mutationFn: () => apiClient.workloads.approveCurrentSecretReferences(instanceId),
    onSuccess: async () => {
      await Promise.all([query.refetch(), queryClient.invalidateQueries({ queryKey: workloadQueryKeys.detail(instanceId) })])
    },
  })

  if (!query.data?.items.length) {
    if (query.isError) return <Alert severity="error">Pending secret rollout status could not be loaded.</Alert>
    return null
  }

  return (
    <Stack spacing={1}>
      {query.data.items.map((item) => (
        <Alert
          key={`${item.parameterName}:${item.state}`}
          severity={item.state === 'ResolutionFailed' ? 'error' : 'warning'}
          action={item.state === 'ResolutionFailed' ? undefined : (
            <Button
              color="inherit"
              size="small"
              disabled={approve.isPending || !operationsOn}
              title={operationsOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
              onClick={() => approve.mutate()}
            >
              Approve and redeploy
            </Button>
          )}
        >
          <Typography component="div" variant="body2" sx={{ fontWeight: 600 }}>{item.parameterName}</Typography>
          {item.state === 'AwaitingApproval'
            ? 'A secret changed in the provider — redeploy to apply it.'
            : item.state === 'ApprovalStateUnavailable'
              ? 'The saved approval state is unavailable. Approve to recover it and redeploy.'
              : 'The secret reference could not be resolved. Fix the provider before redeploying.'}
        </Alert>
      ))}
      {approve.isError ? <Alert severity="error">Approval failed. Check the provider state and try again.</Alert> : null}
    </Stack>
  )
}
