import { useMemo, useState, type ReactNode } from 'react'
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
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { hasPermission, useCanManageIntegrations, useIsCapabilityOn, usePermissions } from '../auth/authStore'
import { CAPABILITY_SWITCHED_OFF_TITLE, CapabilitySwitchedOffNotice } from '../../components/CapabilitySwitchedOffNotice'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import { WorkloadParameterEditForm } from '../workloads/deployment/WorkloadParameterEditForm'
import { declaresVolumes, formValuesOf } from '../workloads/deployment/workloadParameters'
import { WorkloadConsentPanel } from '../workloads/wizard/WorkloadConsentPanel'
import { WorkloadRetainedRestore } from '../workloads/wizard/WorkloadRetainedRestore'
import {
  keptSince,
  offeredChoices,
  restoredVolumes,
  restoreParameters,
  undecidedVolumes,
  useRetainedVolumes,
  type RetainedRestoreChoices,
} from '../workloads/wizard/retainedRestore'
import { errorMessage } from '../workloads/deployment/deploymentErrors'
import { workloadQueryKeys } from '../workloads/queryKeys'
import { ApplicationUpdate, ApplicationWorkloadSettings, type ApplicationLabels } from './ApplicationParts'
import { manifestJsonOf, useApplicationsRealtimeSync, useSingletonApplication } from './applicationQueries'
import type {
  Application,
  ApplicationPreviewResponse,
  ApplicationType,
} from '../../contracts/generated/applications'
import type { RetainedVolumeSummary } from '../../contracts/generated/workloads'

export interface SingletonApplication {
  typeId: string
  workloadId: string
  labels: ApplicationLabels
  title: string
  notDeployed: ReactNode
  removeMessage: string
  purgeLabel: string
  statusKey: readonly unknown[]
}

function useInvalidateApplications(statusKey: readonly unknown[]) {
  const queryClient = useQueryClient()
  return () => {
    void queryClient.invalidateQueries({ queryKey: queryKeys.applications.all })
    void queryClient.invalidateQueries({ queryKey: workloadQueryKeys.all })
    void queryClient.invalidateQueries({ queryKey: statusKey })
  }
}

export function SingletonApplicationDeploymentCard({ app }: { app: SingletonApplication }) {
  const { type, application, isLoading, error } = useSingletonApplication(app.typeId)
  useApplicationsRealtimeSync()
  const operationsOn = useIsCapabilityOn('workloadOperations')
  const canManage = useCanManageIntegrations()
  const subject = app.labels.subject

  return (
    <Card elevation={1} sx={{ borderRadius: 2 }} data-testid={`${app.labels.testId}-deployment`}>
      <CardContent sx={{ p: 3 }}>
        <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
          Deployment
        </Typography>
        {operationsOn ? null : <CapabilitySwitchedOffNotice sx={{ mb: 2 }} />}
        {isLoading ? (
          <CircularProgress size={24} />
        ) : error ? (
          <Alert severity="error" role="alert">
            {errorMessage(error, `The ${subject} deployment could not be read.`)}
          </Alert>
        ) : application ? (
          <Deployed app={app} application={application} type={type} canManage={canManage} />
        ) : (
          <Undeployed app={app} type={type} canManage={canManage} />
        )}
      </CardContent>
    </Card>
  )
}

function Undeployed({
  app,
  type,
  canManage,
}: {
  app: SingletonApplication
  type: ApplicationType | null
  canManage: boolean
}) {
  if (!type) {
    return <Alert severity="warning">This build of Reeve cannot deploy the {app.title}.</Alert>
  }
  return canManage ? (
    <Deploy app={app} type={type} />
  ) : (
    <Typography variant="h6" sx={{ fontWeight: 600 }}>
      The {app.labels.subject} is not deployed
    </Typography>
  )
}

interface Review {
  parameters: Record<string, string | null>
  restored: RetainedVolumeSummary[]
  preview: ApplicationPreviewResponse
}

function RestoreReview({ app, restored }: { app: SingletonApplication; restored: readonly RetainedVolumeSummary[] }) {
  const volumes = restored.map((volume) => `${volume.resourceName}, ${keptSince(volume)}`).join('; ')
  return (
    <Typography variant="body2" data-testid={`${app.labels.testId}-restore-review`}>
      {restored.length > 0
        ? `The ${app.labels.subject} starts with the previous data in ${volumes}.`
        : `The ${app.labels.subject} starts with new, empty storage. The previous data stays kept.`}
    </Typography>
  )
}

function RetainedReadError({ app, error, onRetry }: { app: SingletonApplication; error: unknown; onRetry: () => void }) {
  return (
    <Alert
      severity="error"
      role="alert"
      data-testid={`${app.labels.testId}-retained-error`}
      action={
        <Button color="inherit" size="small" onClick={onRetry}>
          Retry
        </Button>
      }
    >
      {errorMessage(error, `Whether data of a removed ${app.labels.subject} is still kept could not be read.`)}
    </Alert>
  )
}

function Deploy({ app, type }: { app: SingletonApplication; type: ApplicationType }) {
  const invalidate = useInvalidateApplications(app.statusKey)
  const { subject, formTestId } = app.labels
  const permissions = usePermissions()
  const canApprove = hasPermission('workloads.approve', permissions)
  const privilegedInstallOn = useIsCapabilityOn('privilegedInstall')
  const operationsOn = useIsCapabilityOn('workloadOperations')
  const manifestJson = useMemo(() => manifestJsonOf(type.deploymentJson), [type.deploymentJson])
  const [chosen, setChosen] = useState<Record<string, string | null>>({})
  const [review, setReview] = useState<Review | null>(null)
  const [retainedRestore, setRetainedRestore] = useState<RetainedRestoreChoices>({})
  const [undecidedOnSubmit, setUndecidedOnSubmit] = useState(false)
  const queryClient = useQueryClient()

  const keepsData = useMemo(() => declaresVolumes(manifestJson, app.workloadId), [manifestJson, app.workloadId])
  const retainedQuery = useRetainedVolumes(type.typeId, keepsData)
  const retainedVolumes = retainedQuery.data?.items ?? []
  const undecided = undecidedVolumes(retainedVolumes, retainedRestore).length > 0
  const retainedReadError = retainedQuery.isError ? (
    <RetainedReadError app={app} error={retainedQuery.error} onRetry={() => void retainedQuery.refetch()} />
  ) : null
  const undecidedMessage = `Data of a removed ${subject} is still kept. Choose whether to restore it or to start fresh.`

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
    mutationFn: async (settings: Record<string, string | null>) => {
      const parameters = { ...settings, ...restoreParameters(offeredChoices(retainedVolumes, retainedRestore)) }
      return {
        parameters,
        restored: restoredVolumes(retainedVolumes, retainedRestore),
        preview: await apiClient.applications.preview(type.typeId, { parameters }),
      }
    },
    onSuccess: setReview,
  })

  function reviewDeployment(settings: Record<string, string | null>) {
    setChosen(settings)
    setUndecidedOnSubmit(undecided)
    if (!undecided && !retainedQuery.isError) previewMutation.mutate(settings)
  }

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
    onError: () => void queryClient.invalidateQueries({ queryKey: workloadQueryKeys.retainedVolumes(type.typeId) }),
  })

  function back() {
    deployMutation.reset()
    setReview(null)
  }

  const currentValues = useMemo(() => formValuesOf(chosen), [chosen])

  if (review === null) {
    return (
      <Stack spacing={2}>
        <Box>
          <Typography variant="h6" sx={{ fontWeight: 600 }}>
            The {subject} is not deployed
          </Typography>
          {app.notDeployed}
        </Box>
        <DeployFormBody
          app={app}
          loading={baselineQuery.isLoading || retainedQuery.isLoading}
          baselineError={baselineQuery.error}
          onRetryBaseline={() => void baselineQuery.refetch()}
          retainedLoadFailed={retainedQuery.isLoadingError}
          retainedReadError={retainedReadError}
        >
          {retainedVolumes.length > 0 ? (
            <WorkloadRetainedRestore
              moduleId={type.typeId}
              owner="application"
              state={{ retainedRestore }}
              patch={(next) => {
                setRetainedRestore(next.retainedRestore)
                setUndecidedOnSubmit(false)
              }}
              disabled={previewMutation.isPending}
            />
          ) : null}
          <WorkloadParameterEditForm
            manifestJson={manifestJson}
            workloadId={app.workloadId}
            currentValues={currentValues}
            canApprove
            onSubmit={reviewDeployment}
            submitting={previewMutation.isPending}
            testIdSuffix={`${formTestId}-deploy`}
            reservedParameters={reservedParameters}
            submitLabel="Review deployment"
            feedback={
              retainedReadError ??
              deploymentFormFeedback(undecidedOnSubmit ? undecidedMessage : null, previewMutation.error)
            }
          />
        </DeployFormBody>
      </Stack>
    )
  }

  return (
    <DeploymentReview
      app={app}
      review={review}
      canApprove={canApprove}
      privilegedInstallOn={privilegedInstallOn}
      operationsOn={operationsOn}
      undecided={undecided}
      undecidedMessage={undecidedMessage}
      retainedVolumes={retainedVolumes}
      retainedReadFailed={retainedQuery.isError}
      retainedReadError={retainedReadError}
      deployError={deployMutation.error}
      deploying={deployMutation.isPending}
      onBack={back}
      onDeploy={() => deployMutation.mutate(review)}
    />
  )
}

function DeployFormBody({
  app,
  loading,
  baselineError,
  onRetryBaseline,
  retainedLoadFailed,
  retainedReadError,
  children,
}: {
  app: SingletonApplication
  loading: boolean
  baselineError: unknown
  onRetryBaseline: () => void
  retainedLoadFailed: boolean
  retainedReadError: ReactNode
  children: ReactNode
}) {
  if (loading) return <CircularProgress size={24} />
  if (baselineError) {
    return (
      <Alert
        severity="error"
        role="alert"
        data-testid={`${app.labels.testId}-baseline-error`}
        action={
          <Button color="inherit" size="small" onClick={onRetryBaseline}>
            Retry
          </Button>
        }
      >
        {errorMessage(baselineError, `What the ${app.labels.subject} needs could not be read.`)}
      </Alert>
    )
  }
  if (retainedLoadFailed) return retainedReadError
  return <>{children}</>
}

function deploymentFormFeedback(undecidedMessage: string | null, previewError: unknown): ReactNode {
  if (undecidedMessage !== null) {
    return (
      <Alert severity="warning" role="alert">
        {undecidedMessage}
      </Alert>
    )
  }
  if (previewError) {
    return (
      <Alert severity="error" role="alert">
        {errorMessage(previewError, 'The deployment could not be reviewed.')}
      </Alert>
    )
  }
  return null
}

function RestoreStatus({
  app,
  undecided,
  undecidedMessage,
  keptVolumes,
  restored,
}: {
  app: SingletonApplication
  undecided: boolean
  undecidedMessage: string
  keptVolumes: number
  restored: readonly RetainedVolumeSummary[]
}) {
  if (undecided) {
    return (
      <Alert severity="warning" role="alert" data-testid={`${app.labels.testId}-restore-undecided`}>
        {undecidedMessage} Go back to choose.
      </Alert>
    )
  }
  return keptVolumes > 0 || restored.length > 0 ? <RestoreReview app={app} restored={restored} /> : null
}

function DeploymentReview({
  app,
  review,
  canApprove,
  privilegedInstallOn,
  operationsOn,
  undecided,
  undecidedMessage,
  retainedVolumes,
  retainedReadFailed,
  retainedReadError,
  deployError,
  deploying,
  onBack,
  onDeploy,
}: {
  app: SingletonApplication
  review: Review
  canApprove: boolean
  privilegedInstallOn: boolean
  operationsOn: boolean
  undecided: boolean
  undecidedMessage: string
  retainedVolumes: readonly RetainedVolumeSummary[]
  retainedReadFailed: boolean
  retainedReadError: ReactNode
  deployError: unknown
  deploying: boolean
  onBack: () => void
  onDeploy: () => void
}) {
  const { subject, testId } = app.labels
  const { preview } = review
  const privilegedBlocked = preview.requiresPrivilegedInstall && !privilegedInstallOn
  const deployable = preview.consent.ok && preview.requirementsFingerprint !== null

  return (
    <Stack spacing={2} data-testid={`${testId}-deploy-review`}>
      <Typography variant="h6" sx={{ fontWeight: 600 }}>
        Review what the {subject} needs
      </Typography>
      {deployable ? (
        <WorkloadConsentPanel preview={preview.consent} userHasApprove={canApprove} />
      ) : (
        <Alert severity="error" role="alert">
          {preview.consent.error ?? 'The deployment cannot be reviewed with these settings.'}
        </Alert>
      )}
      {retainedReadError}
      <RestoreStatus
        app={app}
        undecided={undecided}
        undecidedMessage={undecidedMessage}
        keptVolumes={retainedVolumes.length}
        restored={review.restored}
      />
      {deployable && privilegedBlocked ? (
        <Stack spacing={1}>
          <Typography variant="body2">
            The {subject} needs more than the baseline, which the <code>privileged-install</code> switch allows.
          </Typography>
          {operationsOn ? <CapabilitySwitchedOffNotice /> : null}
        </Stack>
      ) : null}
      {deployError ? (
        <Alert severity="error" role="alert" data-testid={`${testId}-deploy-error`}>
          {errorMessage(deployError, `The ${subject} could not be deployed.`)}
        </Alert>
      ) : null}
      <Stack direction="row" spacing={1}>
        <Button onClick={onBack} disabled={deploying}>
          Back
        </Button>
        <Button
          variant="contained"
          onClick={onDeploy}
          disabled={
            !operationsOn ||
            !deployable ||
            !canApprove ||
            privilegedBlocked ||
            undecided ||
            retainedReadFailed ||
            deploying
          }
          title={operationsOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
          data-testid={`${testId}-deploy`}
        >
          {deploying ? 'Deploying…' : `Deploy the ${subject}`}
        </Button>
      </Stack>
    </Stack>
  )
}

function Deployed({
  app,
  application,
  type,
  canManage,
}: {
  app: SingletonApplication
  application: Application
  type: ApplicationType | null
  canManage: boolean
}) {
  const invalidate = useInvalidateApplications(app.statusKey)
  const { subject, testId } = app.labels
  const [confirmRemove, setConfirmRemove] = useState(false)
  const [purgeData, setPurgeData] = useState(false)
  const manifestJson = useMemo(() => manifestJsonOf(application.deploymentJson), [application.deploymentJson])
  const updating = application.updateIntentId !== null
  const operationsOn = useIsCapabilityOn('workloadOperations')
  const switchedOffTitle = operationsOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE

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

      {canManage ? (
        <>
          <Stack direction="row" spacing={1}>
            <Button
              variant="outlined"
              onClick={() => enabledMutation.mutate()}
              disabled={!operationsOn || enabledMutation.isPending || updating}
              title={switchedOffTitle}
              data-testid={`${testId}-toggle`}
            >
              {application.enabled ? `Stop the ${subject}` : `Start the ${subject}`}
            </Button>
            <Button
              color="error"
              disabled={!operationsOn || updating}
              title={switchedOffTitle}
              onClick={() => {
                setPurgeData(false)
                setConfirmRemove(true)
              }}
              data-testid={`${testId}-remove`}
            >
              Remove the {subject}
            </Button>
          </Stack>
          {enabledMutation.error ? (
            <Alert severity="error" role="alert">
              {errorMessage(enabledMutation.error, `The ${subject} could not be started or stopped.`)}
            </Alert>
          ) : null}

          <ApplicationUpdate
            application={application}
            type={type}
            workloadId={app.workloadId}
            labels={app.labels}
            onChanged={invalidate}
          />

          {application.workloads.map((workload) => (
            <Box key={workload.workloadInstanceId}>
              <Divider sx={{ mb: 2 }} />
              <ApplicationWorkloadSettings
                workload={workload}
                manifestJson={manifestJson}
                labels={app.labels}
                onChanged={invalidate}
              />
            </Box>
          ))}

          <ConfirmDialog
            open={confirmRemove}
            title={`Remove the ${app.title}?`}
            message={app.removeMessage}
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
              label={app.purgeLabel}
            />
            {removeMutation.error ? (
              <Alert severity="error" role="alert">
                {errorMessage(removeMutation.error, `The ${subject} could not be removed.`)}
              </Alert>
            ) : null}
          </ConfirmDialog>
        </>
      ) : null}
    </Stack>
  )
}
