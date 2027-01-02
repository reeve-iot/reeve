import { useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import CircularProgress from '@mui/material/CircularProgress'
import Collapse from '@mui/material/Collapse'
import Divider from '@mui/material/Divider'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { hasPermission, useIsCapabilityOn, usePermissions } from '../../auth/authStore'
import { CapabilitySwitchedOffNotice } from '../../../components/CapabilitySwitchedOffNotice'
import { workloadQueryKeys } from '../queryKeys'
import { WorkloadAggregateHealth } from './WorkloadAggregateHealth'
import { WorkloadForgetResultDialog } from './WorkloadForgetResultDialog'
import { WorkloadInstancePanel } from './WorkloadInstancePanel'
import { WorkloadParameterEditForm } from './WorkloadParameterEditForm'
import { WorkloadUpdateBanner } from './WorkloadUpdateBanner'
import { sortInstancesWorstFirst } from './workloadState'
import { UPDATE_IN_PROGRESS_MESSAGE, asCommandConflict, errorMessage } from './deploymentErrors'
import { queryClient } from '../../../lib/queryClient'
import { markForSeeding, useSeedQuery } from '../../../lib/useSeedQuery'
import { RetryButton } from '../../../components/RetryButton'
import type { OnReviewUpdate } from './updateReviewSeam'
import type { WorkloadForgetResponse, WorkloadInstanceSummary, WorkloadPluginHealth } from '../../../contracts/generated/workloads'

export function WorkloadDeploymentView({
  moduleInstanceId,
  onReviewUpdate,
  onForgotten,
}: {
  moduleInstanceId: string
  onReviewUpdate: OnReviewUpdate
  onForgotten?: () => void
}) {
  const [forgetResult, setForgetResult] = useState<WorkloadForgetResponse | null>(null)
  const permissions = usePermissions()
  const canManage = hasPermission('integrations.manage', permissions)
  const canApprove = hasPermission('workloads.approve', permissions)

  const listQuery = useQuery({
    queryKey: workloadQueryKeys.list(moduleInstanceId),
    queryFn: ({ signal }) => apiClient.workloads.list(moduleInstanceId, signal),
  })

  const manifestQuery = useQuery({
    queryKey: queryKeys.pluginInstance(moduleInstanceId),
    queryFn: () => apiClient.plugins.getInstance(moduleInstanceId),
    enabled: canApprove,
  })
  const manifestJson = manifestQuery.data?.manifestJson ?? null

  function closeForgetResult() {
    setForgetResult(null)
    onForgotten?.()
  }

  const forgetResultDialog = <WorkloadForgetResultDialog result={forgetResult} onClose={closeForgetResult} />

  if (listQuery.isLoading) {
    return (
      <Box sx={{ display: 'flex', justifyContent: 'center', py: 3 }}>
        <CircularProgress size={24} />
      </Box>
    )
  }

  if (listQuery.isError || !listQuery.data) {
    return (
      <>
        {forgetResultDialog}
        <Alert severity="error">{listQuery.error?.message ?? 'Could not load workloads.'}</Alert>
      </>
    )
  }

  const instances = sortInstancesWorstFirst(listQuery.data.instances)
  const health: WorkloadPluginHealth | undefined = listQuery.data.pluginHealth.find(
    (h) => h.pluginInstanceId === moduleInstanceId,
  )

  return (
    <Stack spacing={2}>
      {forgetResultDialog}
      <WorkloadUpdateBanner moduleInstanceId={moduleInstanceId} onReviewUpdate={onReviewUpdate} canManage={canManage} />

      {health ? (
        <Paper variant="outlined" sx={{ p: 2 }}>
          <WorkloadAggregateHealth health={health} />
        </Paper>
      ) : null}

      {canManage && instances.length > 0 ? (
        <ParameterEditSection
          moduleInstanceId={moduleInstanceId}
          instances={instances}
          canApprove={canApprove}
        />
      ) : null}

      {instances.length === 0 ? (
        <Alert severity="info">
          This plugin has no workload instances yet — they will appear here as the provider schedules them.
        </Alert>
      ) : (
        <Stack spacing={1.5}>
          {instances.map((instance) => (
            <WorkloadInstancePanel
              key={instance.id}
              instance={instance}
              canManage={canManage}
              canApprove={canApprove}
              manifestJson={manifestJson}
              onForgotten={setForgetResult}
            />
          ))}
        </Stack>
      )}
    </Stack>
  )
}

function ParameterEditSection({
  moduleInstanceId,
  instances,
  canApprove,
}: {
  moduleInstanceId: string
  instances: WorkloadInstanceSummary[]
  canApprove: boolean
}) {
  const instanceQuery = useQuery({
    queryKey: queryKeys.pluginInstance(moduleInstanceId),
    queryFn: () => apiClient.plugins.getInstance(moduleInstanceId),
  })

  const manifestJson = instanceQuery.data?.manifestJson ?? null

  return (
    <Paper variant="outlined" sx={{ p: 2 }}>
      <Typography variant="subtitle1" sx={{ fontWeight: 600, mb: 1 }}>
        Parameters
      </Typography>
      {instanceQuery.isLoading ? (
        <CircularProgress size={18} />
      ) : (
        <Stack spacing={1}>
          {instances.map((instance, index) => (
            <Box key={instance.id}>
              {index > 0 ? <Divider sx={{ my: 1 }} /> : null}
              <WorkloadParameterEditRow
                moduleInstanceId={moduleInstanceId}
                instance={instance}
                manifestJson={manifestJson}
                canApprove={canApprove}
              />
            </Box>
          ))}
        </Stack>
      )}
    </Paper>
  )
}

function WorkloadParameterEditRow({
  moduleInstanceId,
  instance,
  manifestJson,
  canApprove,
}: {
  moduleInstanceId: string
  instance: WorkloadInstanceSummary
  manifestJson: string | null
  canApprove: boolean
}) {
  const operationsOn = useIsCapabilityOn('workloadOperations')
  const [open, setOpen] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [saved, setSaved] = useState(false)

  const startingQuery = useSeedQuery({
    queryKey: workloadQueryKeys.list(moduleInstanceId),
    queryFn: ({ signal }) => apiClient.workloads.list(moduleInstanceId, signal),
    enabled: open,
  })
  const starting = startingQuery.data?.instances.find((candidate) => candidate.id === instance.id)

  const detailQuery = useQuery({
    queryKey: workloadQueryKeys.detail(instance.id),
    queryFn: ({ signal }) => apiClient.workloads.detail(instance.id, signal),
    enabled: open,
    retry: false,
  })
  const reservedParameters = detailQuery.data?.reservedParameters ?? []

  const mutation = useMutation({
    mutationFn: (parameters: Record<string, string | null>) =>
      apiClient.workloads.updateParameters(instance.id, { parameters }),
    onSuccess: () => {
      markForSeeding(queryClient, workloadQueryKeys.list(moduleInstanceId))
      setError(null)
      setSaved(true)
    },
    onError: (err) => {
      setSaved(false)
      setError(
        asCommandConflict(err)
          ? UPDATE_IN_PROGRESS_MESSAGE
          : errorMessage(err, 'The parameter change was rejected.'),
      )
    },
  })

  const currentValues: Record<string, string> = {}
  for (const [key, value] of Object.entries(starting?.resolvedParameters ?? {})) {
    currentValues[key] = value ?? ''
  }

  return (
    <Box>
      <Stack direction="row" spacing={2} sx={{ alignItems: 'center' }}>
        <Typography variant="body2" sx={{ fontWeight: 600, flexGrow: 1 }}>
          {instance.workloadId}
        </Typography>
        <Button
          size="small"
          onClick={() => {
            setOpen((v) => !v)
            setSaved(false)
            setError(null)
          }}
          data-testid={`workload-parameters-toggle-${instance.id}`}
        >
          {open ? 'Close' : 'Edit parameters'}
        </Button>
      </Stack>

      <Collapse in={open} unmountOnExit>
        <Divider sx={{ my: 1.5 }} />
        {startingQuery.isError ? (
          <Alert severity="error" action={<RetryButton onRetry={startingQuery.refetch} />}>
            {startingQuery.error?.message}
          </Alert>
        ) : !starting ? (
          <CircularProgress size={18} />
        ) : manifestJson ? (
          <Stack spacing={1.5}>
            <WorkloadParameterEditForm
              manifestJson={manifestJson}
              workloadId={instance.workloadId}
              currentValues={currentValues}
              canApprove={canApprove}
              onSubmit={(parameters) => mutation.mutate(parameters)}
              submitting={mutation.isPending}
              saveBlocked={!operationsOn}
              testIdSuffix={instance.id}
              reservedParameters={reservedParameters}
              provider={instance.provider ?? null}
              feedback={
                <>
                  {operationsOn ? null : <CapabilitySwitchedOffNotice />}
                  {saved ? <Alert severity="success">Parameters updated.</Alert> : null}
                  {error ? (
                    <Alert severity="error" data-testid={`workload-parameters-error-${instance.id}`}>
                      {error}
                    </Alert>
                  ) : null}
                </>
              }
            />
          </Stack>
        ) : (
          <Typography variant="body2" color="textSecondary">
            No editable deployment parameters are available for this workload.
          </Typography>
        )}
      </Collapse>
    </Box>
  )
}
