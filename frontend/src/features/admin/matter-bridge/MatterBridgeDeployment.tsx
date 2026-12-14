import { useMemo, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Checkbox from '@mui/material/Checkbox'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import Divider from '@mui/material/Divider'
import FormControlLabel from '@mui/material/FormControlLabel'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { hasPermission, useIsCapabilityOn, usePermissions } from '../../auth/authStore'
import { CapabilitySwitchedOffNotice } from '../../../components/CapabilitySwitchedOffNotice'
import { ConfirmDialog } from '../../ui/ConfirmDialog'
import { WorkloadParameterEditForm } from '../../workloads/deployment/WorkloadParameterEditForm'
import { WorkloadConsentPanel } from '../../workloads/wizard/WorkloadConsentPanel'
import { UPDATE_IN_PROGRESS_MESSAGE, asCommandConflict, errorMessage } from '../../workloads/deployment/deploymentErrors'
import { workloadQueryKeys } from '../../workloads/queryKeys'
import {
  MATTER_BRIDGE_WORKLOAD_ID,
  manifestJsonOf,
  useApplicationsRealtimeSync,
  useMatterBridgeApplication,
} from './matterBridgeApplication'
import type {
  Application,
  ApplicationPreviewResponse,
  ApplicationType,
  ApplicationWorkload,
} from '../../../contracts/generated/applications'

function useInvalidateApplications() {
  const queryClient = useQueryClient()
  return () => {
    void queryClient.invalidateQueries({ queryKey: queryKeys.applications.all })
    void queryClient.invalidateQueries({ queryKey: workloadQueryKeys.all })
    void queryClient.invalidateQueries({ queryKey: queryKeys.matterBridge.status })
  }
}

export function MatterBridgeDeploymentCard() {
  const { type, application, isLoading, error } = useMatterBridgeApplication()
  useApplicationsRealtimeSync()

  return (
    <Card elevation={1} sx={{ borderRadius: 2 }} data-testid="matter-bridge-deployment">
      <CardContent sx={{ p: 3 }}>
        <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
          Deployment
        </Typography>
        {isLoading ? (
          <CircularProgress size={24} />
        ) : error ? (
          <Alert severity="error" role="alert">
            {errorMessage(error, 'The bridge deployment could not be read.')}
          </Alert>
        ) : application ? (
          <DeployedBridge application={application} />
        ) : type ? (
          <DeployBridge type={type} />
        ) : (
          <Alert severity="warning">This build of Reeve cannot deploy the Matter bridge.</Alert>
        )}
      </CardContent>
    </Card>
  )
}

interface Review {
  parameters: Record<string, string | null>
  preview: ApplicationPreviewResponse
}

function DeployBridge({ type }: { type: ApplicationType }) {
  const invalidate = useInvalidateApplications()
  const permissions = usePermissions()
  const canApprove = hasPermission('workloads.approve', permissions)
  const privilegedInstallOn = useIsCapabilityOn('privilegedInstall')
  const manifestJson = useMemo(() => manifestJsonOf(type.deploymentJson), [type.deploymentJson])
  const [chosen, setChosen] = useState<Record<string, string | null>>({})
  const [review, setReview] = useState<Review | null>(null)

  const baselineQuery = useQuery({
    queryKey: [...queryKeys.applications.types, type.typeId, type.version, 'baseline'],
    queryFn: () => apiClient.applications.preview(type.typeId, {}),
    retry: false,
    staleTime: 60_000,
  })
  const reservedParameters = useMemo(
    () => baselineQuery.data?.consent.workloads.flatMap((workload) => workload.reservedParameters) ?? [],
    [baselineQuery.data],
  )

  const previewMutation = useMutation({
    mutationFn: async (parameters: Record<string, string | null>) => ({
      parameters,
      preview: await apiClient.applications.preview(type.typeId, { parameters }),
    }),
    onSuccess: (result) => {
      setChosen(result.parameters)
      setReview(result)
    },
  })

  const deployMutation = useMutation({
    mutationFn: (accepted: Review) =>
      apiClient.applications.deploy(type.typeId, {
        parameters: accepted.parameters,
        requirementsFingerprint: accepted.preview.requirementsFingerprint ?? '',
      }),
    onSuccess: () => {
      setReview(null)
      invalidate()
    },
  })

  function back() {
    deployMutation.reset()
    setReview(null)
  }

  const currentValues = useMemo(() => {
    const values: Record<string, string> = {}
    for (const [name, value] of Object.entries(chosen)) values[name] = value ?? ''
    return values
  }, [chosen])

  if (review === null) {
    return (
      <Stack spacing={2}>
        <Box>
          <Typography variant="h6" sx={{ fontWeight: 600 }}>
            The bridge is not deployed
          </Typography>
          <Typography variant="body2" color="textSecondary">
            Reeve runs the bridge through its workload provider. Choose its settings, review what it needs, and
            deploy it. Everything else on these pages works before it runs; nothing is exposed to a controller until
            it does.
          </Typography>
          <Typography variant="body2" color="textSecondary" sx={{ mt: 1 }}>
            Run it on a node in the same network segment as the phones and speakers that pair with it: Matter
            discovery is link-local. The IPv6 and mDNS pre-flight and the firewall rules are in{' '}
            <code>docs/operations/matter-bridge.md</code>.
          </Typography>
        </Box>
        {baselineQuery.isLoading ? (
          <CircularProgress size={24} />
        ) : baselineQuery.error ? (
          <Alert
            severity="error"
            role="alert"
            data-testid="matter-bridge-baseline-error"
            action={
              <Button color="inherit" size="small" onClick={() => void baselineQuery.refetch()}>
                Retry
              </Button>
            }
          >
            {errorMessage(baselineQuery.error, 'What the bridge needs could not be read.')}
          </Alert>
        ) : (
          <WorkloadParameterEditForm
            manifestJson={manifestJson}
            workloadId={MATTER_BRIDGE_WORKLOAD_ID}
            currentValues={currentValues}
            canApprove
            onSubmit={(parameters) => previewMutation.mutate(parameters)}
            submitting={previewMutation.isPending}
            testIdSuffix="bridge-deploy"
            reservedParameters={reservedParameters}
            submitLabel="Review deployment"
            feedback={
              previewMutation.error ? (
                <Alert severity="error" role="alert">
                  {errorMessage(previewMutation.error, 'The deployment could not be reviewed.')}
                </Alert>
              ) : null
            }
          />
        )}
      </Stack>
    )
  }

  const { preview } = review
  const privilegedBlocked = preview.requiresPrivilegedInstall && !privilegedInstallOn
  const deployable = preview.consent.ok && preview.requirementsFingerprint !== null

  return (
    <Stack spacing={2} data-testid="matter-bridge-deploy-review">
      <Typography variant="h6" sx={{ fontWeight: 600 }}>
        Review what the bridge needs
      </Typography>
      {deployable ? (
        <WorkloadConsentPanel preview={preview.consent} userHasApprove={canApprove} />
      ) : (
        <Alert severity="error" role="alert">
          {preview.consent.error ?? 'The deployment cannot be reviewed with these settings.'}
        </Alert>
      )}
      {deployable && privilegedBlocked ? (
        <Stack spacing={1}>
          <Typography variant="body2">
            The bridge needs more than the baseline, which the <code>privileged-install</code> switch allows.
          </Typography>
          <CapabilitySwitchedOffNotice />
        </Stack>
      ) : null}
      {deployMutation.error ? (
        <Alert severity="error" role="alert" data-testid="matter-bridge-deploy-error">
          {errorMessage(deployMutation.error, 'The bridge could not be deployed.')}
        </Alert>
      ) : null}
      <Stack direction="row" spacing={1}>
        <Button onClick={back} disabled={deployMutation.isPending}>
          Back
        </Button>
        <Button
          variant="contained"
          onClick={() => deployMutation.mutate(review)}
          disabled={!deployable || !canApprove || privilegedBlocked || deployMutation.isPending}
          data-testid="matter-bridge-deploy"
        >
          {deployMutation.isPending ? 'Deploying…' : 'Deploy the bridge'}
        </Button>
      </Stack>
    </Stack>
  )
}

function DeployedBridge({ application }: { application: Application }) {
  const invalidate = useInvalidateApplications()
  const [confirmRemove, setConfirmRemove] = useState(false)
  const [purgeData, setPurgeData] = useState(false)
  const manifestJson = useMemo(() => manifestJsonOf(application.deploymentJson), [application.deploymentJson])

  const enabledMutation = useMutation({
    mutationFn: () => apiClient.applications.setEnabled(application.id, !application.enabled),
    onSuccess: invalidate,
  })

  const removeMutation = useMutation({
    mutationFn: () => apiClient.applications.remove(application.id, purgeData),
    onSuccess: () => {
      setConfirmRemove(false)
      setPurgeData(false)
      invalidate()
    },
  })

  return (
    <Stack spacing={2}>
      <Stack direction="row" sx={{ justifyContent: 'space-between', alignItems: 'flex-start', gap: 2 }}>
        <Box>
          <Typography variant="h6" sx={{ fontWeight: 600 }}>
            {application.displayName}
          </Typography>
          <Typography variant="body2" color="textSecondary">
            {application.version
              ? `Version ${application.version}`
              : 'Reeve has no record of the version its workloads run.'}
          </Typography>
        </Box>
        <Stack direction="row" spacing={1} sx={{ flexWrap: 'wrap' }}>
          <Chip
            size="small"
            label={application.enabled ? 'Running' : 'Stopped'}
            color={application.enabled ? 'success' : 'default'}
          />
          {application.workloads.map((workload) => (
            <Chip key={workload.workloadInstanceId} size="small" variant="outlined" label={workload.state} />
          ))}
        </Stack>
      </Stack>

      <Stack direction="row" spacing={1}>
        <Button
          variant="outlined"
          onClick={() => enabledMutation.mutate()}
          disabled={enabledMutation.isPending}
          data-testid="matter-bridge-toggle"
        >
          {application.enabled ? 'Stop the bridge' : 'Start the bridge'}
        </Button>
        <Button
          color="error"
          onClick={() => {
            setPurgeData(false)
            setConfirmRemove(true)
          }}
          data-testid="matter-bridge-remove"
        >
          Remove the bridge
        </Button>
      </Stack>
      {enabledMutation.error ? (
        <Alert severity="error" role="alert">
          {errorMessage(enabledMutation.error, 'The bridge could not be started or stopped.')}
        </Alert>
      ) : null}

      {application.workloads.map((workload) => (
        <Box key={workload.workloadInstanceId}>
          <Divider sx={{ mb: 2 }} />
          <ApplicationWorkloadSettings workload={workload} manifestJson={manifestJson} />
        </Box>
      ))}

      <ConfirmDialog
        open={confirmRemove}
        title="Remove the Matter bridge?"
        message="Its workload is torn down and every controller loses the bridge until it is deployed again."
        confirmLabel="Remove"
        onConfirm={() => removeMutation.mutate()}
        onCancel={() => {
          removeMutation.reset()
          setPurgeData(false)
          setConfirmRemove(false)
        }}
        busy={removeMutation.isPending}
      >
        <FormControlLabel
          control={<Checkbox checked={purgeData} onChange={(event) => setPurgeData(event.target.checked)} />}
          label="Also delete its data. The fabrics are lost and every controller has to commission the bridge again."
        />
        {removeMutation.error ? (
          <Alert severity="error" role="alert">
            {errorMessage(removeMutation.error, 'The bridge could not be removed.')}
          </Alert>
        ) : null}
      </ConfirmDialog>
    </Stack>
  )
}

function ApplicationWorkloadSettings({
  workload,
  manifestJson,
}: {
  workload: ApplicationWorkload
  manifestJson: string | null
}) {
  const invalidate = useInvalidateApplications()
  const permissions = usePermissions()
  const canApprove = hasPermission('workloads.approve', permissions)
  const operationsOn = useIsCapabilityOn('workloadOperations')
  const [saved, setSaved] = useState(false)

  const detailQuery = useQuery({
    queryKey: workloadQueryKeys.detail(workload.workloadInstanceId),
    queryFn: ({ signal }) => apiClient.workloads.detail(workload.workloadInstanceId, signal),
    retry: false,
  })

  const mutation = useMutation({
    mutationFn: (parameters: Record<string, string | null>) =>
      apiClient.workloads.updateParameters(workload.workloadInstanceId, { parameters }),
    onSuccess: () => {
      setSaved(true)
      invalidate()
    },
    onError: () => setSaved(false),
  })

  if (detailQuery.isLoading) return <CircularProgress size={18} />
  if (detailQuery.error || !detailQuery.data) {
    return (
      <Alert severity="error" role="alert">
        {errorMessage(detailQuery.error, 'The bridge settings could not be read.')}
      </Alert>
    )
  }

  const detail = detailQuery.data
  const currentValues: Record<string, string> = {}
  for (const [name, value] of Object.entries(detail.instance.resolvedParameters ?? {})) currentValues[name] = value ?? ''

  return (
    <Stack spacing={1.5}>
      <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>
        Settings
      </Typography>
      <WorkloadParameterEditForm
        key={detail.instance.desiredSpecHash ?? workload.workloadInstanceId}
        manifestJson={manifestJson}
        workloadId={workload.workloadId}
        currentValues={currentValues}
        canApprove={canApprove}
        onSubmit={(parameters) => {
          setSaved(false)
          mutation.mutate(parameters)
        }}
        submitting={mutation.isPending}
        saveBlocked={!operationsOn}
        testIdSuffix="bridge-settings"
        reservedParameters={detail.reservedParameters}
        provider={detail.instance.provider ?? null}
        feedback={
          <>
            {operationsOn ? null : <CapabilitySwitchedOffNotice />}
            {saved ? <Alert severity="success">Settings saved. The bridge restarts with them.</Alert> : null}
            {mutation.error ? (
              <Alert severity="error" role="alert" data-testid="matter-bridge-settings-error">
                {asCommandConflict(mutation.error)
                  ? UPDATE_IN_PROGRESS_MESSAGE
                  : errorMessage(mutation.error, 'The settings were not saved.')}
              </Alert>
            ) : null}
          </>
        }
      />
    </Stack>
  )
}
