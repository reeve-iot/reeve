import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Dialog from '@mui/material/Dialog'
import DialogTitle from '@mui/material/DialogTitle'
import DialogContent from '@mui/material/DialogContent'
import DialogActions from '@mui/material/DialogActions'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import Divider from '@mui/material/Divider'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import CheckCircleIcon from '@mui/icons-material/CheckCircle'
import ReportProblemOutlinedIcon from '@mui/icons-material/ReportProblemOutlined'
import { apiClient } from '../../../lib/api'
import { formatTimestamp } from '../../../lib/formatDate'
import { InfoCallout } from '../../../components/InfoCallout'
import { workloadQueryKeys } from '../queryKeys'
import { useWorkloadRealtimeSync } from '../useWorkloadRealtimeSync'
import { WORKLOADS_APPROVE } from '../wizard/wizardTypes'
import { useIsCapabilityOn, usePermissions } from '../../auth/authStore'
import { CapabilitySwitchedOffNotice } from '../../../components/CapabilitySwitchedOffNotice'
import type {
  WorkloadUpdateDiffResponse,
  WorkloadUpdateIntentDetailResponse,
  WorkloadUpdateParkedResponse,
} from '../../../contracts/generated/workloads'
import { WorkloadPrivilegeDiffPanel } from './WorkloadPrivilegeDiffPanel'
import { everyReviewedWorkload } from './reviewedInstances'
import { WorkloadUpdatePhaseStepper } from './WorkloadUpdatePhaseStepper'
import { WorkloadUpdateEvidencePanel } from './WorkloadUpdateEvidencePanel'

export interface WorkloadUpdateFlowDialogProps {
  moduleInstanceId: string
  pluginTypeId: string
  toVersion: string
  open: boolean
  onClose: () => void
  observeOnly?: boolean
  observeIntentId?: string | null
  gatedByPluginInstall?: boolean
}

const ROLLBACK_PHASES = new Set(['RollingBack', 'RolledBack', 'RollbackFailed'])

function loadingBody(testId: string) {
  return (
    <Stack sx={{ py: 4, alignItems: 'center' }} data-testid={testId}>
      <CircularProgress />
    </Stack>
  )
}

interface ObservedBodyState {
  detailLoading: () => boolean
  detail: WorkloadUpdateIntentDetailResponse | undefined
  abandonRefusedBySwap: boolean
  abandonGatedByPermission: boolean
  walkFailing: boolean
  abandonError: string | null
}

function observedBody(state: ObservedBodyState) {
  const { detail } = state
  if (state.detailLoading()) return loadingBody('update-detail-loading')
  if (!detail) {
    return (
      <Alert severity="error" data-testid="update-detail-error">
        The update intent could not be loaded.
      </Alert>
    )
  }
  return (
    <Stack spacing={2}>
      {state.abandonRefusedBySwap && (
        <InfoCallout tone="warning">
          <Typography variant="body2" data-testid="abandon-swap-notice">
            This update is already swapping the plugin module to the new version, which cannot be
            undone. It keeps retrying on its own — if a replica stays behind, check the “module swap
            incomplete” issue on the plugin.
          </Typography>
        </InfoCallout>
      )}
      {state.abandonGatedByPermission && (
        <InfoCallout tone="warning">
          <Typography variant="body2" data-testid="abandon-required-notice">
            Abandoning a running update requires the{' '}
            <Box component="code" sx={{ fontFamily: 'monospace' }}>
              workloads.approve
            </Box>{' '}
            permission — ask an administrator.
          </Typography>
        </InfoCallout>
      )}
      {state.walkFailing && detail.walkFault && (
        <Alert severity="error" data-testid="update-walk-fault">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>
            The update is failing
            {detail.walkFaultSinceUtc ? ` since ${formatTimestamp(detail.walkFaultSinceUtc)}` : ''}
          </Typography>
          <Typography variant="body2" data-testid="update-walk-fault-text">
            {detail.walkFault}
          </Typography>
        </Alert>
      )}
      {state.abandonError && (
        <Alert severity="error" data-testid="update-abandon-error">
          {state.abandonError}
        </Alert>
      )}
      <ProgressWatch detailPhase={detail.phase} intent={detail} />
    </Stack>
  )
}

function observeOnlyBody(statusLoading: () => boolean) {
  if (statusLoading()) return loadingBody('update-detail-loading')
  return (
    <Alert severity="info" data-testid="update-none-observed">
      There is no active update to watch for this deployment.
    </Alert>
  )
}

function parkedSection(parked: WorkloadUpdateParkedResponse | null | undefined) {
  return parked ? parkedNotice(parked) : null
}

function parkedNotice(parked: WorkloadUpdateParkedResponse) {
  return (
    <InfoCallout tone="warning" sx={{ p: 2 }}>
      <Box data-testid="update-parked-reasons">
        <Typography variant="subtitle2" gutterBottom>
          This update is parked awaiting approval
        </Typography>
        <Typography variant="body2" color="textSecondary" gutterBottom>
          Version {parked.pendingApprovalVersion} was held back because:
        </Typography>
        <Stack direction="row" spacing={1} sx={{ flexWrap: 'wrap', gap: 1 }}>
          {parked.parkReasons.map((r) => (
            <Chip key={r} size="small" color="warning" label={r} />
          ))}
        </Stack>
        <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 1.5 }}>
          Closing this dialog leaves the version parked and the notice comes back. Reject it to
          decline this version for good — nothing is installed, and it is not offered again.
        </Typography>
      </Box>
    </InfoCallout>
  )
}

function addedWorkloadLine(preview: WorkloadUpdateDiffResponse, id: string) {
  const addedPrivileged = everyReviewedWorkload(preview).some(
    (w) => w.workloadId === id && w.isAdded && w.addedWorkloadRequiresApproval,
  )
  return (
    <Typography
      key={id}
      variant="body2"
      data-testid={`added-workload-${id}`}
      data-privileged={addedPrivileged ? 'true' : 'false'}
      sx={{ color: addedPrivileged ? 'errorText.main' : 'successText.main', fontWeight: addedPrivileged ? 600 : 400 }}
    >
      {addedPrivileged ? '⚠ Adds privileged deployment ' : '+ Adds deployment '}
      {id}
    </Typography>
  )
}

function versionSummary(preview: WorkloadUpdateDiffResponse, toVersion: string) {
  return (
    <Box data-testid="update-summary">
      <Typography variant="subtitle2" gutterBottom>
        Version change
      </Typography>
      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
        <Chip size="small" variant="outlined" label={preview.fromVersion ?? '(current)'} />
        <Typography variant="body2">→</Typography>
        <Chip size="small" color="primary" label={preview.toVersion ?? toVersion} />
      </Stack>
      {(preview.addedWorkloadIds.length > 0 || preview.removedWorkloadIds.length > 0) && (
        <Stack spacing={0.5} sx={{ mt: 1 }}>
          {preview.addedWorkloadIds.map((id) => addedWorkloadLine(preview, id))}
          {preview.removedWorkloadIds.map((id) => (
            <Typography
              key={id}
              variant="body2"
              data-testid={`removed-workload-${id}`}
              sx={{ color: 'text.secondary' }}
            >
              − Removes deployment {id}
            </Typography>
          ))}
        </Stack>
      )}
    </Box>
  )
}

function releaseNotes(preview: WorkloadUpdateDiffResponse) {
  return (
    <Box data-testid="update-changelog">
      <Typography variant="subtitle2" gutterBottom>
        Release notes
      </Typography>
      {preview.informationalNotes.length > 0 ? (
        <Stack spacing={0.5} component="ul" sx={{ pl: 3, m: 0 }}>
          {preview.informationalNotes.map((note, i) => (
            <li key={i}>
              <Typography variant="body2">{note}</Typography>
            </li>
          ))}
        </Stack>
      ) : (
        <Typography variant="body2" color="textSecondary" data-testid="update-no-changelog">
          No release notes provided for this update. (Reeve shows any backend-derived informational change
          notes here; this release carried none.)
        </Typography>
      )}
    </Box>
  )
}

function approveRequiredNotice() {
  return (
    <InfoCallout tone="warning">
      <Stack
        direction="row"
        spacing={1}
        data-testid="approve-required-notice"
        sx={{ alignItems: 'flex-start' }}
      >
        <ReportProblemOutlinedIcon color="warning" aria-hidden />
        <Typography variant="body2">
          Approving this update requires the{' '}
          <Box component="code" sx={{ fontFamily: 'monospace' }}>
            workloads.approve
          </Box>{' '}
          permission — ask an administrator to approve or grant it.
        </Typography>
      </Stack>
    </InfoCallout>
  )
}

function newRequiredParametersNotice() {
  return (
    <InfoCallout tone="warning">
      <Stack
        direction="row"
        spacing={1}
        data-testid="new-required-params-notice"
        sx={{ alignItems: 'flex-start' }}
      >
        <ReportProblemOutlinedIcon color="warning" aria-hidden />
        <Typography variant="body2">
          This update needs new configuration that cannot be supplied here. The server will refuse the
          approve until the new deployment settings are resolved — set them first, then approve.
        </Typography>
      </Stack>
    </InfoCallout>
  )
}

interface PreviewBodyState {
  loading: () => boolean
  previewError: () => boolean
  preview: WorkloadUpdateDiffResponse | undefined
  previewBlocked: boolean
  parked: () => WorkloadUpdateParkedResponse | null | undefined
  approveGatedByPermission: boolean
  blockedByNewRequiredParameters: boolean
  approveError: string | null
  toVersion: string
}

function previewBody(state: PreviewBodyState) {
  const { preview } = state
  if (state.loading()) return loadingBody('update-preview-loading')
  if (state.previewError()) {
    return (
      <Alert severity="error" data-testid="update-blocked">
        The update diff could not be loaded. The update is blocked until the preview succeeds.
      </Alert>
    )
  }
  if (!preview) {
    return (
      <Alert severity="error" data-testid="update-blocked">
        No update diff was returned. The update is blocked.
      </Alert>
    )
  }

  if (state.previewBlocked) {
    return (
      <Alert severity="error" data-testid="update-blocked">
        {preview.error ??
          'The update diff could not be computed. The update is blocked — approval is disabled until the diff is available.'}
      </Alert>
    )
  }

  return (
    <Stack spacing={2}>
      <Alert severity="info" data-testid="type-wide-approval-notice">
        Approval covers this plugin type and all its instances.
      </Alert>
      {parkedSection(state.parked())}

      {versionSummary(preview, state.toVersion)}

      {releaseNotes(preview)}

      <Divider />

      {state.approveGatedByPermission && approveRequiredNotice()}

      {state.blockedByNewRequiredParameters && newRequiredParametersNotice()}

      <WorkloadPrivilegeDiffPanel diff={preview} />

      {state.approveError && (
        <Alert severity="error" data-testid="update-approve-error">
          {state.approveError}
        </Alert>
      )}
    </Stack>
  )
}

function abandonConfirmTitle(rollback: boolean, endsWithoutRollback: boolean): string {
  if (rollback) return 'Stop the rollback?'
  if (endsWithoutRollback) return 'End this update without rollback?'
  return 'Abandon this update?'
}

function abandonConfirmBody(
  rollback: boolean,
  endsWithoutRollback: boolean,
  detail: WorkloadUpdateIntentDetailResponse | undefined,
): string {
  if (rollback) {
    return 'The previous version has not come back. Abandoning now stops trying to restore it and marks the update failed — the deployment is left as it is, for you to reconcile by hand.'
  }
  if (endsWithoutRollback) {
    return `This update is past the point where it can be rolled back. Ending it undoes nothing: the deployment is left where it stands, and${detail?.currentStage ? " the stage '" + detail.currentStage + "'" : ' the stage that was running'} may have taken effect. Reconcile the deployment by hand afterwards, then retry the update.`
  }
  if (detail?.cohortSize && detail.cohortSize > 1) {
    return 'Before the version commit, abandoning this update rolls back the whole cohort (all instances). The previous version is restored, and the deployment keeps reporting progress until the rollback finishes.'
  }
  return 'Before the version commit, abandoning this update restores the previous version, and the deployment keeps reporting progress until the rollback finishes.'
}

function abandonConfirmButtonLabel(pending: boolean, rollback: boolean, endsWithoutRollback: boolean): string {
  if (pending) return 'Abandoning…'
  if (rollback) return 'Stop and mark failed'
  if (endsWithoutRollback) return 'End without rollback'
  return 'Abandon and roll back'
}

function errorMessageOr(err: unknown, fallback: string): string {
  return err instanceof Error ? err.message : fallback
}

function abandonFlags(detail: WorkloadUpdateIntentDetailResponse | undefined, userHasApprove: boolean) {
  const walkFailing = !!detail && !detail.isTerminal && !!detail.walkFault
  const abandonRefusedBySwap = !!detail && !detail.isTerminal && detail.phase === 'SwappingModule' && !walkFailing
  const pastPointOfNoReturn = !!detail && !!detail.pointOfNoReturn?.passedAtUtc && detail.phase !== 'RollingBack'
  const showAbandon = !!detail && !detail.isTerminal && !abandonRefusedBySwap && (!pastPointOfNoReturn || walkFailing)
  const abandonGatedByPermission = showAbandon && !userHasApprove
  const abandonAbandonsTheRollback = detail?.phase === 'RollingBack'
  const abandonEndsWithoutRollback =
    !!detail && !detail.isTerminal && !abandonAbandonsTheRollback && !!detail.pointOfNoReturn?.passedAtUtc
  return {
    walkFailing,
    abandonRefusedBySwap,
    showAbandon,
    abandonGatedByPermission,
    abandonAbandonsTheRollback,
    abandonEndsWithoutRollback,
  }
}

interface UpdateBodyState {
  observedId: string | null
  observeOnly: boolean
  observed: ObservedBodyState
  statusLoading: () => boolean
  preview: PreviewBodyState
}

function updateBody(state: UpdateBodyState) {
  if (state.observedId) return observedBody(state.observed)
  if (state.observeOnly) return observeOnlyBody(state.statusLoading)
  return previewBody(state.preview)
}

export default function WorkloadUpdateFlowDialog({
  moduleInstanceId,
  pluginTypeId,
  toVersion,
  open,
  onClose,
  observeOnly = false,
  observeIntentId = null,
  gatedByPluginInstall = true,
}: WorkloadUpdateFlowDialogProps) {
  const queryClient = useQueryClient()
  const permissions = usePermissions()
  const userHasApprove = permissions.includes(WORKLOADS_APPROVE)
  const pluginInstallOn = useIsCapabilityOn('pluginInstall') || !gatedByPluginInstall

  useWorkloadRealtimeSync()

  const statusQuery = useQuery({
    queryKey: workloadQueryKeys.updatesList(moduleInstanceId),
    queryFn: ({ signal }) => apiClient.workloads.updates.list(moduleInstanceId, signal),
    enabled: open,
    retry: false,
    refetchInterval: (query) =>
      query.state.data?.activeIntentId ? 3000 : false,
  })

  const activeIntentId = statusQuery.data?.activeIntentId ?? null

  const observedId = observeOnly ? activeIntentId ?? observeIntentId ?? null : activeIntentId

  const parkedQuery = useQuery({
    queryKey: workloadQueryKeys.updatesParked(moduleInstanceId),
    queryFn: ({ signal }) => apiClient.workloads.updates.parked(moduleInstanceId, signal),
    enabled: open && !observeOnly,
    retry: false,
  })

  const previewQuery = useQuery({
    queryKey: workloadQueryKeys.updatePreview(moduleInstanceId, toVersion),
    queryFn: ({ signal }) =>
      apiClient.workloads.updates.preview({ moduleInstanceId, toVersion }, signal),
    enabled: open && !activeIntentId && !observeOnly,
    retry: false,
    staleTime: 0,
  })

  const detailQuery = useQuery({
    queryKey: observedId ? workloadQueryKeys.updateDetail(observedId) : ['workloads', 'updates', 'detail', 'none'],
    queryFn: ({ signal }) => apiClient.workloads.updates.detail(observedId as string, signal),
    enabled: open && !!observedId,
    retry: false,
    refetchInterval: (query) => (query.state.data && !query.state.data.isTerminal ? 3000 : false),
  })

  const [abandonTarget, setAbandonTarget] = useState<string | null>(null)
  const confirmAbandonOpen = abandonTarget !== null && abandonTarget === observedId
  const [abandonError, setAbandonError] = useState<string | null>(null)
  const abandonMutation = useMutation({
    mutationFn: (intentId: string) => apiClient.workloads.updates.abandon(intentId),
    onSuccess: () => {
      setAbandonError(null)
      setAbandonTarget(null)
      void queryClient.invalidateQueries({ queryKey: workloadQueryKeys.updates })
      void detailQuery.refetch()
    },
    onError: (err) => {
      setAbandonError(errorMessageOr(err, 'The update could not be abandoned.'))
    },
  })

  const [approveError, setApproveError] = useState<string | null>(null)
  const approveMutation = useMutation({
    mutationFn: () => apiClient.pluginMarketplace.approveAutoUpdate(pluginTypeId, toVersion),
    onSuccess: () => {
      setApproveError(null)
      void queryClient.invalidateQueries({ queryKey: workloadQueryKeys.updates })
      void statusQuery.refetch()
    },
    onError: (err) => {
      setApproveError(errorMessageOr(err, 'The update could not be approved.'))
    },
  })

  const [rejectError, setRejectError] = useState<string | null>(null)
  const rejectMutation = useMutation({
    mutationFn: () => apiClient.pluginMarketplace.rejectAutoUpdate(pluginTypeId, toVersion),
    onSuccess: () => {
      setRejectError(null)
      void queryClient.invalidateQueries({ queryKey: workloadQueryKeys.updates })
      onClose()
    },
    onError: (err) => {
      setRejectError(errorMessageOr(err, 'The update could not be rejected.'))
    },
  })

  if (!open) return null

  const preview = previewQuery.data
  const detail = detailQuery.data

  const previewBlocked = !!preview && !preview.ok
  const requiresApprove = !!preview?.requiresApprove
  const approveGatedByPermission = requiresApprove && !userHasApprove
  const blockedByNewRequiredParameters = !!preview?.anyNewRequiredParameters

  const {
    walkFailing,
    abandonRefusedBySwap,
    showAbandon,
    abandonGatedByPermission,
    abandonAbandonsTheRollback,
    abandonEndsWithoutRollback,
  } = abandonFlags(detail, userHasApprove)

  const body = updateBody({
    observedId,
    observeOnly,
    observed: {
      detailLoading: () => detailQuery.isLoading,
      detail,
      abandonRefusedBySwap,
      abandonGatedByPermission,
      walkFailing,
      abandonError,
    },
    statusLoading: () => statusQuery.isLoading,
    preview: {
      loading: () => statusQuery.isLoading || previewQuery.isLoading,
      previewError: () => previewQuery.isError,
      preview,
      previewBlocked,
      parked: () => parkedQuery.data,
      approveGatedByPermission,
      blockedByNewRequiredParameters,
      approveError,
      toVersion,
    },
  })

  const showApprove = !observeOnly && !activeIntentId && !!preview && !previewBlocked
  const approveDisabled =
    approveGatedByPermission || blockedByNewRequiredParameters || approveMutation.isPending || !pluginInstallOn

  const showReject = !observeOnly && !activeIntentId && !!parkedQuery.data

  return (
    <Dialog
      open={open}
      onClose={onClose}
      maxWidth="md"
      fullWidth
      data-testid="update-flow-dialog"
      aria-labelledby="update-flow-title"
    >
      <DialogTitle id="update-flow-title">Update deployment to {toVersion}</DialogTitle>
      <DialogContent dividers>
        {pluginInstallOn ? null : <CapabilitySwitchedOffNotice sx={{ mb: 2 }} />}
        {body}
        {rejectError && (
          <Alert severity="error" data-testid="update-reject-error" sx={{ mt: 2 }}>
            {rejectError}
          </Alert>
        )}
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose} variant="outlined" data-testid="update-flow-close">
          Close
        </Button>
        {showAbandon && (
          <Button
            onClick={() => setAbandonTarget(observedId)}
            variant="outlined"
            color="error"
            disabled={abandonGatedByPermission || abandonMutation.isPending || !pluginInstallOn}
            data-testid="update-abandon-button"
          >
            {abandonEndsWithoutRollback ? 'End without rollback' : 'Abandon update'}
          </Button>
        )}
        {showReject && (
          <Button
            onClick={() => rejectMutation.mutate()}
            variant="outlined"
            color="warning"
            disabled={rejectMutation.isPending || !pluginInstallOn}
            data-testid="update-reject-button"
          >
            {rejectMutation.isPending ? 'Rejecting…' : 'Reject this version'}
          </Button>
        )}
        {showApprove && (
          <Button
            onClick={() => approveMutation.mutate()}
            variant="contained"
            color="primary"
            disabled={approveDisabled}
            data-testid="update-approve-button"
          >
            {approveMutation.isPending ? 'Approving…' : 'Approve & update'}
          </Button>
        )}
      </DialogActions>

      <Dialog
        open={confirmAbandonOpen}
        onClose={() => setAbandonTarget(null)}
        maxWidth="xs"
        fullWidth
        data-testid="abandon-confirm-dialog"
        aria-labelledby="abandon-confirm-title"
      >
        <DialogTitle id="abandon-confirm-title">
          {abandonConfirmTitle(abandonAbandonsTheRollback, abandonEndsWithoutRollback)}
        </DialogTitle>
        <DialogContent>
          <Typography variant="body2" data-testid="abandon-confirm-body">
            {abandonConfirmBody(abandonAbandonsTheRollback, abandonEndsWithoutRollback, detail)}
          </Typography>
        </DialogContent>
        <DialogActions>
          <Button
            onClick={() => setAbandonTarget(null)}
            variant="outlined"
            data-testid="abandon-confirm-cancel"
          >
            Keep waiting
          </Button>
          <Button
            onClick={() => abandonTarget && abandonMutation.mutate(abandonTarget)}
            variant="contained"
            color="error"
            disabled={abandonMutation.isPending}
            data-testid="abandon-confirm-button"
          >
            {abandonConfirmButtonLabel(abandonMutation.isPending, abandonAbandonsTheRollback, abandonEndsWithoutRollback)}
          </Button>
        </DialogActions>
      </Dialog>
    </Dialog>
  )
}

function ProgressWatch({
  detailPhase,
  intent,
}: {
  detailPhase: string
  intent: WorkloadUpdateIntentDetailResponse
}) {
  const terminal = intent.isTerminal
  const isRollback = ROLLBACK_PHASES.has(detailPhase)

  if (terminal && detailPhase === 'Completed') {
    return (
      <Stack spacing={2} data-testid="update-success" sx={{ py: 2, alignItems: 'center' }}>
        <CheckCircleIcon color="success" sx={{ fontSize: 48 }} aria-hidden />
        <Typography variant="h6">Update complete</Typography>
        <Typography variant="body2" color="textSecondary">
          Updated to {intent.toVersion}.
        </Typography>
      </Stack>
    )
  }

  if (terminal && isRollback) {
    const rollbackFailed = detailPhase === 'RollbackFailed'
    return (
      <Stack spacing={2}>
        <Alert
          severity="error"
          data-testid={rollbackFailed ? 'update-rollback-failed' : 'update-rolled-back'}
          icon={<ReportProblemOutlinedIcon />}
        >
          <Typography variant="subtitle2" gutterBottom>
            {rollbackFailed ? 'Rollback failed — manual intervention required' : 'Update rolled back'}
          </Typography>
          <Typography variant="body2">
            {intent.error ??
              (rollbackFailed
                ? 'The rollback did not complete. Inspect the evidence below and reconcile the deployment manually.'
                : 'The update failed its health gate and the previous version was restored.')}
          </Typography>
        </Alert>

        {intent.evidence ? (
          <WorkloadUpdateEvidencePanel evidence={intent.evidence} />
        ) : (
          <Typography variant="caption" color="textSecondary">
            No rollback evidence was captured for this intent.
          </Typography>
        )}
      </Stack>
    )
  }

  return (
    <Stack spacing={2}>
      {cohortWaitingNotice(detailPhase, intent, terminal)}
      {isRollback && !terminal ? (
        <Alert
          severity="warning"
          data-testid="update-rolling-back"
          icon={<ReportProblemOutlinedIcon />}
        >
          <Typography variant="body2">
            The update failed its health gate and is rolling back to the previous version. This is not
            complete yet — leave this open until it reports a final outcome.
          </Typography>
        </Alert>
      ) : null}
      <WorkloadUpdatePhaseStepper intent={intent} />
    </Stack>
  )
}

function cohortWaitingNotice(
  detailPhase: string,
  intent: WorkloadUpdateIntentDetailResponse,
  terminal: boolean,
) {
  const waiting =
    detailPhase === 'StagingParams' &&
    intent.currentStage === 'stage.params' &&
    intent.currentStageStatus?.state === 'Working' &&
    !!intent.currentStageStatus.detail?.trim() &&
    !terminal
  if (!waiting) return null
  return (
    <Alert severity="info" data-testid="update-cohort-waiting">
      <Typography variant="body2">{intent.currentStageStatus?.detail}</Typography>
    </Alert>
  )
}
