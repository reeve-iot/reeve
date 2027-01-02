import { useMemo, useState } from 'react'
import { useMutation } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import CircularProgress from '@mui/material/CircularProgress'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../lib/api'
import { hasPermission, useIsCapabilityOn, usePermissions } from '../auth/authStore'
import { CAPABILITY_SWITCHED_OFF_TITLE, CapabilitySwitchedOffNotice } from '../../components/CapabilitySwitchedOffNotice'
import { WorkloadParameterEditForm } from '../workloads/deployment/WorkloadParameterEditForm'
import { WorkloadConsentPanel } from '../workloads/wizard/WorkloadConsentPanel'
import { UPDATE_IN_PROGRESS_MESSAGE, asCommandConflict, errorMessage } from '../workloads/deployment/deploymentErrors'
import { workloadQueryKeys } from '../workloads/queryKeys'
import WorkloadUpdateFlowDialog from '../workloads/update/WorkloadUpdateFlowDialog'
import { manifestJsonOf } from './applicationQueries'
import type {
  Application,
  ApplicationType,
  ApplicationUpdatePreviewResponse,
  ApplicationWorkload,
} from '../../contracts/generated/applications'
import { useSeedQuery, markForSeeding } from '../../lib/useSeedQuery'
import { queryClient } from '../../lib/queryClient'
import { RetryButton } from '../../components/RetryButton'

export interface ApplicationLabels {
  subject: string
  testId: string
  formTestId: string
}

export function ApplicationWorkloadSettings({
  workload,
  manifestJson,
  labels,
  showDescriptions = false,
}: {
  workload: ApplicationWorkload
  manifestJson: string | null
  labels: ApplicationLabels
  showDescriptions?: boolean
}) {
  const permissions = usePermissions()
  const canApprove = hasPermission('workloads.approve', permissions)
  const operationsOn = useIsCapabilityOn('workloadOperations')
  const [saved, setSaved] = useState(false)

  const detailQuery = useSeedQuery({
    queryKey: workloadQueryKeys.detail(workload.workloadInstanceId),
    queryFn: ({ signal }) => apiClient.workloads.detail(workload.workloadInstanceId, signal),
    retry: false,
  })

  const mutation = useMutation({
    mutationFn: (parameters: Record<string, string | null>) =>
      apiClient.workloads.updateParameters(workload.workloadInstanceId, { parameters }),
    onSuccess: () => {
      markForSeeding(queryClient, workloadQueryKeys.detail(workload.workloadInstanceId))
      setSaved(true)
    },
    onError: () => setSaved(false),
  })

  if (detailQuery.isLoading) return <CircularProgress size={18} />
  if (!detailQuery.data) {
    return (
      <Alert severity="error" role="alert" action={<RetryButton onRetry={detailQuery.refetch} />}>
        {errorMessage(detailQuery.error, `The ${labels.subject} settings could not be read.`)}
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
        testIdSuffix={`${labels.formTestId}-settings`}
        reservedParameters={detail.reservedParameters}
        provider={detail.instance.provider ?? null}
        showDescriptions={showDescriptions}
        feedback={
          <>
            {saved ? <Alert severity="success">Settings saved. The {labels.subject} restarts with them.</Alert> : null}
            {mutation.error ? (
              <Alert severity="error" role="alert" data-testid={`${labels.testId}-settings-error`}>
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

export function ApplicationUpdate({
  application,
  type,
  workloadId,
  labels,
}: {
  application: Application
  type: ApplicationType | null
  workloadId: string
  labels: ApplicationLabels
}) {
  const [watchedIntentId, setWatchedIntentId] = useState<string | null>(null)
  return (
    <>
      {watchedIntentId ? (
        <WorkloadUpdateFlowDialog
          moduleInstanceId={application.id}
          pluginTypeId={application.typeId}
          toVersion={application.availableVersion ?? application.version ?? ''}
          open
          onClose={() => setWatchedIntentId(null)}
          observeOnly
          observeIntentId={watchedIntentId}
          capability="workloadOperations"
        />
      ) : null}
      <ApplicationUpdateNotice
        application={application}
        type={type}
        workloadId={workloadId}
        labels={labels}
        onWatch={setWatchedIntentId}
      />
    </>
  )
}

function ApplicationUpdateNotice({
  application,
  type,
  workloadId,
  labels,
  onWatch,
}: {
  application: Application
  type: ApplicationType | null
  workloadId: string
  labels: ApplicationLabels
  onWatch: (intentId: string) => void
}) {
  const permissions = usePermissions()
  const canApprove = hasPermission('workloads.approve', permissions)
  const [reviewing, setReviewing] = useState(false)
  const workload = application.workloads.find((candidate) => candidate.workloadId === workloadId)
  const updateIntentId = application.updateIntentId

  if (updateIntentId) {
    return (
      <Alert
        severity="info"
        data-testid={`${labels.testId}-updating`}
        action={
          <Button
            color="inherit"
            size="small"
            onClick={() => onWatch(updateIntentId)}
            data-testid={`${labels.testId}-watch-update`}
          >
            Watch
          </Button>
        }
      >
        {application.availableVersion
          ? `The ${labels.subject} is being updated to version ${application.availableVersion}.`
          : `The ${labels.subject} is being updated.`}
      </Alert>
    )
  }

  if (!application.availableVersion || !type || !workload || type.version !== application.availableVersion) {
    return null
  }

  if (!reviewing) {
    return (
      <Alert
        severity="info"
        data-testid={`${labels.testId}-update-available`}
        action={
          canApprove ? (
            <Button
              color="inherit"
              size="small"
              onClick={() => setReviewing(true)}
              disabled={!application.enabled}
              data-testid={`${labels.testId}-review-update`}
            >
              Review the update
            </Button>
          ) : undefined
        }
      >
        This build of Reeve has version {application.availableVersion} of the {labels.subject}, and the {labels.subject}{' '}
        runs {application.version}. It keeps running {application.version} until you update it.
        {application.enabled ? null : ` Start the ${labels.subject} to update it.`}
      </Alert>
    )
  }

  return (
    <UpdateApplicationReview
      application={application}
      type={type}
      workload={workload}
      labels={labels}
      onClose={() => setReviewing(false)}
    />
  )
}

interface UpdateReview {
  parameters: Record<string, string | null>
  preview: ApplicationUpdatePreviewResponse
}

function PrivilegedUpdateBlockedNotice({ version, subject }: { version: string; subject: string }) {
  const operationsOn = useIsCapabilityOn('workloadOperations')
  return (
    <Stack spacing={1}>
      <Typography variant="body2">
        Version {version} needs more than the {subject} was allowed so far, which the <code>privileged-install</code>{' '}
        switch allows.
      </Typography>
      {operationsOn ? <CapabilitySwitchedOffNotice /> : null}
    </Stack>
  )
}

function UpdateApplicationReview({
  application,
  type,
  workload,
  labels,
  onClose,
}: {
  application: Application
  type: ApplicationType
  workload: ApplicationWorkload
  labels: ApplicationLabels
  onClose: () => void
}) {
  const privilegedInstallOn = useIsCapabilityOn('privilegedInstall')
  const operationsOn = useIsCapabilityOn('workloadOperations')
  const manifestJson = useMemo(() => manifestJsonOf(type.deploymentJson), [type.deploymentJson])
  const [chosen, setChosen] = useState<Record<string, string | null> | null>(null)
  const [review, setReview] = useState<UpdateReview | null>(null)

  const detailQuery = useSeedQuery({
    queryKey: workloadQueryKeys.detail(workload.workloadInstanceId),
    queryFn: ({ signal }) => apiClient.workloads.detail(workload.workloadInstanceId, signal),
    retry: false,
  })

  const previewMutation = useMutation({
    mutationFn: async (parameters: Record<string, string | null>) => ({
      parameters,
      preview: await apiClient.applications.previewUpdate(application.id, { parameters }),
    }),
    onSuccess: (result) => {
      setChosen(result.parameters)
      setReview(result)
    },
  })

  const updateMutation = useMutation({
    mutationFn: (accepted: UpdateReview) =>
      apiClient.applications.update(application.id, {
        parameters: accepted.parameters,
        requirementsFingerprint: accepted.preview.requirementsFingerprint ?? '',
      }),
    onSuccess: () => {
      onClose()
    },
  })

  if (detailQuery.isLoading) return <CircularProgress size={18} />
  if (!detailQuery.data) {
    return (
      <Alert severity="error" role="alert" action={<RetryButton onRetry={detailQuery.refetch} />}>
        {errorMessage(detailQuery.error, `The ${labels.subject} settings could not be read.`)}
      </Alert>
    )
  }

  const detail = detailQuery.data
  const currentValues: Record<string, string> = {}
  for (const [name, value] of Object.entries(chosen ?? detail.instance.resolvedParameters ?? {})) {
    currentValues[name] = value ?? ''
  }

  if (review === null) {
    return (
      <Stack spacing={2} data-testid={`${labels.testId}-update-settings`}>
        <Box>
          <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>
            Update to version {application.availableVersion}
          </Typography>
          <Typography variant="body2" color="textSecondary">
            These are the settings of version {application.availableVersion}, filled in with the ones the{' '}
            {labels.subject} runs with. Settings it did not have before start at their defaults.
          </Typography>
        </Box>
        <WorkloadParameterEditForm
          manifestJson={manifestJson}
          workloadId={workload.workloadId}
          currentValues={currentValues}
          canApprove
          onSubmit={(parameters) => previewMutation.mutate(parameters)}
          submitting={previewMutation.isPending}
          testIdSuffix={`${labels.formTestId}-update`}
          reservedParameters={detail.reservedParameters}
          provider={detail.instance.provider ?? null}
          submitLabel="Review the update"
          feedback={
            <>
              {previewMutation.error ? (
                <Alert severity="error" role="alert">
                  {errorMessage(previewMutation.error, 'The update could not be reviewed.')}
                </Alert>
              ) : null}
              <Button onClick={onClose} disabled={previewMutation.isPending}>
                Cancel
              </Button>
            </>
          }
        />
      </Stack>
    )
  }

  const { preview } = review
  const privilegedBlocked = preview.requiresPrivilegedInstall && !privilegedInstallOn
  const updatable = preview.consent.ok && preview.requirementsFingerprint !== null

  return (
    <Stack spacing={2} data-testid={`${labels.testId}-update-review`}>
      <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>
        Review what version {preview.toVersion} needs
      </Typography>
      {updatable ? (
        <WorkloadConsentPanel preview={preview.consent} userHasApprove />
      ) : (
        <Alert severity="error" role="alert">
          {preview.consent.error ?? 'The update cannot be reviewed with these settings.'}
        </Alert>
      )}
      {updatable && privilegedBlocked ? (
        <PrivilegedUpdateBlockedNotice version={preview.toVersion} subject={labels.subject} />
      ) : null}
      <Typography variant="body2" color="textSecondary">
        Reeve starts the new version, checks that it is healthy and goes back to version {preview.fromVersion} if it is
        not.
      </Typography>
      {updateMutation.error ? (
        <Alert severity="error" role="alert" data-testid={`${labels.testId}-update-error`}>
          {errorMessage(updateMutation.error, `The ${labels.subject} could not be updated.`)}
        </Alert>
      ) : null}
      <Stack direction="row" spacing={1}>
        <Button
          onClick={() => {
            updateMutation.reset()
            setReview(null)
          }}
          disabled={updateMutation.isPending}
        >
          Back
        </Button>
        <Button
          variant="contained"
          onClick={() => updateMutation.mutate(review)}
          disabled={!operationsOn || !updatable || privilegedBlocked || updateMutation.isPending}
          title={operationsOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
          data-testid={`${labels.testId}-update`}
        >
          {updateMutation.isPending ? 'Updating…' : `Update to ${preview.toVersion}`}
        </Button>
      </Stack>
    </Stack>
  )
}
