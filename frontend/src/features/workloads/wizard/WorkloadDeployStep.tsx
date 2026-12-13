import { useEffect, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Checkbox from '@mui/material/Checkbox'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import Collapse from '@mui/material/Collapse'
import Divider from '@mui/material/Divider'
import FormControlLabel from '@mui/material/FormControlLabel'
import LinearProgress from '@mui/material/LinearProgress'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { workloadQueryKeys } from '../queryKeys'
import { useWorkloadRealtimeSync } from '../useWorkloadRealtimeSync'
import { WorkloadConsentPanel } from './WorkloadConsentPanel'
import { WORKLOADS_APPROVE } from './wizardTypes'
import type { WorkloadInstanceSummary } from '../../../contracts/generated/workloads'
import type { WorkloadWizardStepProps } from './wizardTypes'
import { pluralize } from '../../../lib/plural'

export type DeployPhase = 'idle' | 'pending' | 'installed' | 'error'

export interface WorkloadDeployInstallState {
  phase: DeployPhase
  moduleInstanceId: string | null
  errorMessage: string | null
}

export interface WorkloadDeployStepExtraProps {
  install: WorkloadDeployInstallState
  onDeploy: () => void
  onRetry?: () => void
  consentInherited?: boolean
  deployBlockedReason?: string
}

export type WorkloadDeployStepProps = WorkloadWizardStepProps & WorkloadDeployStepExtraProps

const FAILED_STATES = new Set(['Failed', 'Degraded', 'VersionSkew', 'Unknown'])

function isFailish(state: string): boolean {
  return FAILED_STATES.has(state)
}

const CONFIG_BLOCKED_STATES = new Set(['PendingConfiguration'])

function isConfigBlocked(state: string): boolean {
  return CONFIG_BLOCKED_STATES.has(state)
}

function isSettling(state: string): boolean {
  return (
    state !== 'Healthy' &&
    state !== 'Suspended' &&
    state !== 'ExternallyManaged' &&
    !isFailish(state) &&
    !isConfigBlocked(state)
  )
}

const LIVE_POLL_MS = 3000

function stateColor(state: string): 'success' | 'error' | 'warning' | 'default' {
  if (state === 'Healthy') return 'success'
  if (isFailish(state)) return 'error'
  if (state === 'Suspended') return 'default'
  return 'warning'
}

export function WorkloadDeployStep({
  target,
  state,
  patch,
  onValidityChange,
  userPermissions,
  install,
  onDeploy,
  onRetry,
  consentInherited = false,
  deployBlockedReason,
}: WorkloadDeployStepProps) {
  const retry = onRetry ?? onDeploy
  const [reviewOpen, setReviewOpen] = useState(false)
  useWorkloadRealtimeSync()

  useEffect(() => {
    onValidityChange({
      canAdvance: install.phase === 'installed',
      blockingReason:
        install.phase === 'installed' ? undefined : 'Deploy the workloads to finish.',
    })
    // eslint-disable-next-line react-hooks/exhaustive-deps -- onValidityChange is a stable shell ref.
  }, [install.phase])

  const moduleInstanceId = install.moduleInstanceId

  const listQuery = useQuery({
    queryKey: workloadQueryKeys.list(moduleInstanceId ?? undefined),
    enabled: moduleInstanceId !== null,
    queryFn: ({ signal }) => apiClient.workloads.list(moduleInstanceId!, signal),
  })

  const instances: WorkloadInstanceSummary[] = listQuery.data?.instances ?? []

  const finalConsentQuery = useQuery({
    queryKey: [
      ...workloadQueryKeys.installPreview,
      'consent',
      target.repositoryId,
      target.version,
      state.provider,
      state.parameters,
    ],
    enabled: install.phase !== 'installed',
    queryFn: ({ signal }) =>
      apiClient.workloads.installPreview.consent(
        {
          repositoryId: target.repositoryId,
          version: target.version,
          parameters: state.parameters,
        },
        signal,
      ),
    retry: false,
    staleTime: 0,
  })

  const finalConsent = finalConsentQuery.data
  const finalConsentOk = !!finalConsent && finalConsent.ok
  const disclosesSomething =
    finalConsentOk &&
    (finalConsent.requiresApprove ||
      finalConsent.workloads.some((w) => w.requiresApprove || w.privileges.length > 0))
  const asksForAck = disclosesSomething && !consentInherited
  const finalAckMissing = asksForAck && !state.deploymentConsentAcknowledged

  return (
    <Stack spacing={3}>
      <Box>
        <Typography variant="h6" gutterBottom>
          Deploy
        </Typography>
        <Typography variant="body2" color="textSecondary">
          Reeve will create this plugin&apos;s workloads on the selected provider and reconcile them to
          the desired state. You can watch each workload come up below.
        </Typography>
      </Box>

      {install.phase !== 'installed' && finalConsentOk && disclosesSomething && consentInherited && (
        <Box>
          <Button
            size="small"
            onClick={() => setReviewOpen((o) => !o)}
            data-testid="deploy-consent-review-toggle"
          >
            {reviewOpen ? 'Hide what this plugin runs with' : 'Show what this plugin runs with'}
          </Button>
          <Collapse in={reviewOpen} unmountOnExit>
            <Box sx={{ mt: 1 }} data-testid="deploy-consent-review">
              <WorkloadConsentPanel
                preview={finalConsent}
                userHasApprove={userPermissions.includes(WORKLOADS_APPROVE)}
              />
            </Box>
          </Collapse>
        </Box>
      )}

      {install.phase !== 'installed' && finalConsentOk && asksForAck && (
        <Box data-testid="deploy-consent-recheck">
          <Typography variant="subtitle1" gutterBottom>
            What you are about to deploy
          </Typography>
          <Typography variant="body2" color="textSecondary" sx={{ mb: 1.5 }}>
            This is the final list, generated by Reeve against the options you chose. It is what your
            approval is recorded against.
          </Typography>
          <WorkloadConsentPanel
            preview={finalConsent}
            userHasApprove={userPermissions.includes(WORKLOADS_APPROVE)}
          />
          <FormControlLabel
            data-testid="deploy-consent-ack"
            sx={{ mt: 1 }}
            control={
              <Checkbox
                checked={state.deploymentConsentAcknowledged}
                onChange={(e) => patch({ deploymentConsentAcknowledged: e.target.checked })}
              />
            }
            label="I have reviewed the final list above and approve deploying these workloads."
          />
        </Box>
      )}

      {install.phase !== 'installed' && (finalConsentQuery.isError || (finalConsent && !finalConsent.ok)) && (
        <Alert severity="warning" data-testid="deploy-consent-unavailable">
          The final consent summary could not be loaded, so it is not shown here. Reeve still checks the
          privileges you approved when the install runs.
        </Alert>
      )}

      {install.phase === 'idle' && (
        <Box>
          <Button
            variant="contained"
            onClick={onDeploy}
            disabled={finalAckMissing || deployBlockedReason !== undefined}
            title={deployBlockedReason}
            data-testid="workload-deploy-button"
          >
            Deploy
          </Button>
          {deployBlockedReason !== undefined && (
            <Typography
              variant="caption"
              color="textSecondary"
              sx={{ display: 'block', mt: 0.5 }}
              data-testid="deploy-pool-blocking-reason"
            >
              {deployBlockedReason}
            </Typography>
          )}
          {finalAckMissing && (
            <Typography
              variant="caption"
              color="textSecondary"
              sx={{ display: 'block', mt: 0.5 }}
              data-testid="deploy-consent-blocking-reason"
            >
              Acknowledge the final list above to deploy.
            </Typography>
          )}
        </Box>
      )}

      {install.phase === 'pending' && (
        <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }} data-testid="workload-deploy-pending">
          <CircularProgress size={18} />
          <Typography variant="body2">Installing the plugin and scheduling its workloads…</Typography>
        </Stack>
      )}

      {install.phase === 'error' && install.errorMessage && (
        <Box>
          <Alert severity="error" role="alert" data-testid="workload-deploy-error">
            <Typography variant="body2" sx={{ fontWeight: 600 }}>
              Deployment failed
            </Typography>
            <Typography variant="caption" color="textSecondary">
              {install.errorMessage}
            </Typography>
          </Alert>
          <Button
            variant="contained"
            onClick={retry}
            disabled={finalAckMissing}
            data-testid="workload-deploy-retry"
            sx={{ mt: 1.5 }}
          >
            Retry
          </Button>
        </Box>
      )}

      {install.phase === 'installed' && (
        <Box data-testid="workload-deploy-status">
          {listQuery.isLoading && (
            <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
              <CircularProgress size={18} />
              <Typography variant="body2">Waiting for the first workload status…</Typography>
            </Stack>
          )}

          {listQuery.isError && (
            <Alert severity="warning">
              Installed. The workload status could not be loaded yet — it will refresh automatically as
              the provider reports back.
            </Alert>
          )}

          {!listQuery.isLoading && !listQuery.isError && instances.length === 0 && (
            <Alert severity="info">
              Installed. No workloads have been scheduled yet — they will appear here as the provider
              accepts them.
            </Alert>
          )}

          {instances.length > 0 && (
            <Stack spacing={2}>
              {instances.map((wl) => (
                <WorkloadStatusRow key={wl.id} instance={wl} />
              ))}
            </Stack>
          )}
        </Box>
      )}
    </Stack>
  )
}

function WorkloadStatusRow({ instance }: { instance: WorkloadInstanceSummary }) {
  const failing = isFailish(instance.state)

  return (
    <Box
      data-testid={`workload-status-${instance.workloadId}`}
      sx={{ border: 1, borderColor: 'divider', borderRadius: 1, p: 2 }}
    >
      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap' }} useFlexGap>
        <Typography variant="body2" sx={{ fontWeight: 600 }}>
          {instance.workloadId}
        </Typography>
        <Chip
          size="small"
          color={stateColor(instance.state)}
          label={instance.state}
          data-testid={`workload-state-chip-${instance.workloadId}`}
        />
        {instance.restartCount > 0 && (
          <Chip size="small" variant="outlined" label={pluralize(instance.restartCount, 'restart')} />
        )}
      </Stack>

      {instance.stateMessage && (
        <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 0.5 }}>
          {instance.stateMessage}
        </Typography>
      )}

      <WorkloadProvisioningBar
        state={instance.state}
        percent={instance.provisioningPercent}
        workloadId={instance.workloadId}
      />

      {isConfigBlocked(instance.state) && (
        <Typography
          variant="caption"
          color="warningText"
          sx={{ display: 'block', mt: 0.5 }}
          data-testid={`workload-state-reason-${instance.workloadId}`}
        >
          {instance.stateReason}
        </Typography>
      )}

      {isSettling(instance.state) && (
        <WorkloadLiveProgress id={instance.id} workloadId={instance.workloadId} />
      )}

      {failing && <WorkloadFailureDiagnostics id={instance.id} workloadId={instance.workloadId} />}
    </Box>
  )
}

function WorkloadLiveProgress({ id, workloadId }: { id: string; workloadId: string }) {
  const [logsOpen, setLogsOpen] = useState(true)

  const detailQuery = useQuery({
    queryKey: workloadQueryKeys.detail(id),
    queryFn: ({ signal }) => apiClient.workloads.detail(id, signal),
    refetchInterval: LIVE_POLL_MS,
  })

  const logsQuery = useQuery({
    queryKey: [...workloadQueryKeys.logs(id), 'live'],
    queryFn: ({ signal }) =>
      apiClient.workloads.logs(id, { previous: false, tailLines: 200 }, signal),
    refetchInterval: LIVE_POLL_MS,
  })

  const status = detailQuery.data?.status
  const logs = logsQuery.data
  const hasLogs = !!logs && logs.providerAvailable && logs.lines.length > 0

  return (
    <Box sx={{ mt: 1.5 }} data-testid={`workload-live-${workloadId}`}>

      <Typography variant="body2" color="textSecondary">
        {status
          ? `Provider phase: ${status.phase}${status.providerReady ? '' : ' (not ready yet)'}`
          : 'Deploying — pulling the container image and starting it. The first install can take a minute.'}
      </Typography>
      <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
        {status?.message ?? 'Live output from the container appears below as soon as it starts.'}
      </Typography>

      <Button
        size="small"
        onClick={() => setLogsOpen((o) => !o)}
        sx={{ mt: 0.5, px: 0.5 }}
        data-testid={`workload-live-logs-toggle-${workloadId}`}
      >
        {logsOpen ? 'Hide live logs' : 'Show live logs'}
      </Button>
      <Collapse in={logsOpen}>
        {hasLogs ? (
          <Box
            component="pre"
            data-testid={`workload-live-logs-${workloadId}`}
            sx={{
              m: 0,
              mt: 0.5,
              p: 1,
              maxHeight: 220,
              overflow: 'auto',
              fontSize: '0.75rem',
              bgcolor: 'action.hover',
              borderRadius: 1,
              whiteSpace: 'pre-wrap',
              wordBreak: 'break-all',
            }}
          >
            {logs.lines
              .map((l) => (l.isRestartMarker ? '── container restarted ──' : l.text))
              .join('\n')}
          </Box>
        ) : (
          <Stack direction="row" spacing={1} sx={{ alignItems: 'center', mt: 0.5 }}>
            <CircularProgress size={14} />
            <Typography variant="caption" color="textSecondary">
              {logs?.message ?? 'Waiting for the container to produce logs…'}
            </Typography>
          </Stack>
        )}
      </Collapse>
    </Box>
  )
}

function WorkloadProvisioningBar({
  state,
  percent,
  workloadId,
}: {
  state: string
  percent?: number | null
  workloadId: string
}) {
  const determinate = percent != null
  const showBar = determinate || isSettling(state)
  if (!showBar) return null

  return (
    <LinearProgress
      data-testid={`workload-pull-progress-${workloadId}`}
      variant={determinate ? 'determinate' : 'indeterminate'}
      value={determinate ? percent : undefined}
      sx={{ mt: 1, borderRadius: 1 }}
    />
  )
}

function WorkloadFailureDiagnostics({ id, workloadId }: { id: string; workloadId: string }) {
  const detailQuery = useQuery({
    queryKey: workloadQueryKeys.detail(id),
    queryFn: ({ signal }) => apiClient.workloads.detail(id, signal),
  })

  const logsQuery = useQuery({
    queryKey: [...workloadQueryKeys.logs(id), 'previous'],
    queryFn: ({ signal }) => apiClient.workloads.logs(id, { previous: true, tailLines: 200 }, signal),
  })

  const status = detailQuery.data?.status
  const logs = logsQuery.data

  return (
    <Box sx={{ mt: 1.5 }} data-testid={`workload-diagnostics-${workloadId}`}>
      <Divider sx={{ mb: 1 }} />

      <Typography variant="subtitle2" color="textSecondary">
        Provider status
      </Typography>
      {detailQuery.isLoading ? (
        <CircularProgress size={14} />
      ) : status ? (
        <Stack spacing={0.25} sx={{ mb: 1 }}>
          <Typography variant="body2">
            Phase: {status.phase}
            {status.providerReady ? '' : ' (not ready)'}
          </Typography>
          {status.message && (
            <Typography variant="body2" color="textSecondary">
              {status.message}
            </Typography>
          )}
          {status.observedImage && (
            <Typography variant="caption" color="textSecondary">
              Image: {status.observedImage}
            </Typography>
          )}
        </Stack>
      ) : (
        <Typography variant="body2" color="textSecondary" sx={{ mb: 1 }}>
          No live provider status is available for this workload yet.
        </Typography>
      )}

      <Typography variant="subtitle2" color="textSecondary">
        Previous container logs
      </Typography>
      {logsQuery.isLoading ? (
        <CircularProgress size={14} />
      ) : logs && logs.providerAvailable && logs.lines.length > 0 ? (
        <Box
          component="pre"
          data-testid={`workload-logs-${workloadId}`}
          sx={{
            m: 0,
            mt: 0.5,
            p: 1,
            maxHeight: 200,
            overflow: 'auto',
            fontSize: '0.75rem',
            bgcolor: 'action.hover',
            borderRadius: 1,
            whiteSpace: 'pre-wrap',
            wordBreak: 'break-all',
          }}
        >
          {logs.lines
            .map((l) => (l.isRestartMarker ? '── container restarted ──' : l.text))
            .join('\n')}
        </Box>
      ) : (
        <Typography variant="body2" color="textSecondary">
          {logs?.message ?? 'No previous-container logs are available.'}
        </Typography>
      )}
    </Box>
  )
}
