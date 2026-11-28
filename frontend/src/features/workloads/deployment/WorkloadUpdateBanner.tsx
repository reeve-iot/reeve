import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Button from '@mui/material/Button'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { workloadQueryKeys } from '../queryKeys'
import type { OnReviewUpdate } from './updateReviewSeam'

export function WorkloadUpdateBanner({
  moduleInstanceId,
  onReviewUpdate,
}: {
  moduleInstanceId: string
  onReviewUpdate: OnReviewUpdate
}) {
  const parkedQuery = useQuery({
    queryKey: workloadQueryKeys.updatesParked(moduleInstanceId),
    queryFn: ({ signal }) => apiClient.workloads.updates.parked(moduleInstanceId, signal),
    retry: false,
  })

  const listQuery = useQuery({
    queryKey: workloadQueryKeys.updatesList(moduleInstanceId),
    queryFn: ({ signal }) => apiClient.workloads.updates.list(moduleInstanceId, signal),
  })

  const parked = parkedQuery.data
  const status = listQuery.data
  const activeIntent =
    status?.activeIntentId != null
      ? status.intents.find((i) => i.id === status.activeIntentId) ?? null
      : null

  const instanceQuery = useQuery({
    queryKey: queryKeys.pluginInstance(moduleInstanceId),
    queryFn: () => apiClient.plugins.getInstance(moduleInstanceId),
    enabled: !!parked || !!activeIntent,
  })
  const pluginTypeId = instanceQuery.data?.pluginTypeId ?? null

  if (parked) {
    return (
      <Alert
        severity="warning"
        data-testid="workload-update-parked-banner"
        action={
          <Button
            color="inherit"
            size="small"
            disabled={!pluginTypeId}
            onClick={() =>
              onReviewUpdate({
                moduleInstanceId,
                pluginTypeId: pluginTypeId!,
                toVersion: parked.pendingApprovalVersion,
              })
            }
          >
            Review &amp; approve
          </Button>
        }
      >
        Update to <strong>{parked.pendingApprovalVersion}</strong> is parked — review &amp; approve it to
        proceed.
      </Alert>
    )
  }

  if (activeIntent) {
    return (
      <Alert
        severity="info"
        data-testid="workload-update-active-banner"
        action={
          <Button
            color="inherit"
            size="small"
            disabled={!pluginTypeId}
            onClick={() =>
              onReviewUpdate({ moduleInstanceId, pluginTypeId: pluginTypeId!, toVersion: activeIntent.toVersion })
            }
          >
            View
          </Button>
        }
      >
        Update to <strong>{activeIntent.toVersion}</strong> is in progress ({activeIntent.phase}).
      </Alert>
    )
  }

  return null
}
