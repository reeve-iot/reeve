import { useEffect } from 'react'
import { useQuery } from '@tanstack/react-query'
import {
  Alert,
  Box,
  Button,
  Card,
  CardContent,
  CircularProgress,
  Divider,
  Stack,
  Typography,
} from '@mui/material'
import CheckCircleIcon from '@mui/icons-material/CheckCircle'
import ErrorIcon from '@mui/icons-material/Error'
import WarningAmberIcon from '@mui/icons-material/WarningAmber'
import InfoIcon from '@mui/icons-material/Info'
import RefreshIcon from '@mui/icons-material/Refresh'
import { apiClient } from '../../../lib/api'
import { workloadQueryKeys } from '../queryKeys'
import type {
  WorkloadPreflightCheck,
  WorkloadPreflightPreviewResponse,
} from '../../../contracts/workloadContracts'
import type { WorkloadWizardStepProps } from './wizardTypes'
import { CopyableSnippet } from './CopyableSnippet'
import { adjustedAutomaticallyNote, isDegradationCheckId } from '../deployment/degradationText'

function isBlockingCheck(check: WorkloadPreflightCheck): boolean {
  return !check.passed && check.severity === 'error'
}

function workloadHasBlockingError(workload: WorkloadPreflightPreviewResponse['workloads'][number]): boolean {
  return workload.checks.some(isBlockingCheck)
}

function CheckIcon({ check }: { check: WorkloadPreflightCheck }) {
  if (check.passed && isDegradationCheckId(check.id)) return <InfoIcon fontSize="small" color="info" />
  if (check.passed) return <CheckCircleIcon fontSize="small" color="success" />
  if (check.severity === 'error') return <ErrorIcon fontSize="small" color="error" />
  if (check.severity === 'warning') return <WarningAmberIcon fontSize="small" color="warning" />
  return <InfoIcon fontSize="small" color="info" />
}

function CheckRow({
  check,
  onRerun,
  rerunning,
}: {
  check: WorkloadPreflightCheck
  onRerun: () => void
  rerunning: boolean
}) {
  const isBlocking = isBlockingCheck(check)
  const isDegradation = isDegradationCheckId(check.id)
  return (
    <Box data-testid={`preflight-check-${check.id}`} sx={{ py: 1 }}>
      <Stack direction="row" spacing={1} sx={{ alignItems: 'flex-start' }}>
        <Box sx={{ mt: '2px' }}>
          <CheckIcon check={check} />
        </Box>
        <Box sx={{ flexGrow: 1 }}>
          <Typography variant="body2">{check.message}</Typography>
          {isDegradation && check.passed && (
            <Typography variant="body2" color="textSecondary">
              {adjustedAutomaticallyNote}
            </Typography>
          )}
          {check.fixSnippet && <CopyableSnippet text={check.fixSnippet} />}
        </Box>
        {!check.passed && !isDegradation && (
          <Button
            size="small"
            variant={isBlocking ? 'outlined' : 'text'}
            color={isBlocking ? 'error' : 'inherit'}
            startIcon={rerunning ? <CircularProgress size={14} /> : <RefreshIcon />}
            disabled={rerunning}
            onClick={onRerun}
          >
            Re-run
          </Button>
        )}
      </Stack>
    </Box>
  )
}

function PreflightChecklist({
  data,
  onRerun,
  rerunning,
}: {
  data: WorkloadPreflightPreviewResponse
  onRerun: () => void
  rerunning: boolean
}) {
  if (!data.ok) {
    return (
      <Alert severity="error">
        {data.error ?? 'Preflight could not run for this provider. This step cannot proceed.'}
      </Alert>
    )
  }

  if (data.workloads.length === 0) {
    return (
      <Alert severity="success">
        No prerequisites to satisfy for the selected provider — you can continue.
      </Alert>
    )
  }

  return (
    <Stack spacing={2}>
      {data.workloads.map((wl) => (
        <Card variant="outlined" key={wl.workloadId} data-testid={`preflight-workload-${wl.workloadId}`}>
          <CardContent>
            <Stack direction="row" spacing={1} sx={{ alignItems: 'center', mb: 1 }}>
              <Typography variant="subtitle1">{wl.workloadId}</Typography>
              {workloadHasBlockingError(wl) ? (
                <ErrorIcon fontSize="small" color="error" />
              ) : wl.checks.every((check) => check.passed) ? (
                <CheckCircleIcon fontSize="small" color="success" />
              ) : (
                <WarningAmberIcon fontSize="small" color="warning" />
              )}
            </Stack>
            <Divider />
            {wl.checks.map((check) => (
              <CheckRow
                key={check.id}
                check={check}
                onRerun={onRerun}
                rerunning={rerunning}
              />
            ))}
          </CardContent>
        </Card>
      ))}
    </Stack>
  )
}

export function WorkloadPrerequisitesStep({
  target,
  state,
  onValidityChange,
  parametersStepPrecedes = true,
}: WorkloadWizardStepProps & {
  parametersStepPrecedes?: boolean
}) {
  const provider = state.provider

  const preflightQuery = useQuery({
    queryKey: [
      ...workloadQueryKeys.installPreview,
      'preflight',
      target.repositoryId,
      target.version,
      provider,
      state.parameters,
    ],
    enabled: provider !== null,
    queryFn: ({ signal }) =>
      apiClient.workloads.installPreview.preflight(
        {
          repositoryId: target.repositoryId,
          version: target.version,
          provider: provider!,
          parameters: state.parameters,
        },
        signal,
      ),
  })

  const data = preflightQuery.data

  useEffect(() => {
    if (provider === null) {
      onValidityChange({
        canAdvance: false,
        blockingReason: 'Pick a provider first, then Reeve can check its prerequisites.',
      })
      return
    }
    if (preflightQuery.isLoading || preflightQuery.isFetching) {
      onValidityChange({ canAdvance: false, blockingReason: 'Running preflight checks…' })
      return
    }
    if (preflightQuery.isError || !data) {
      onValidityChange({
        canAdvance: false,
        blockingReason: 'Preflight could not run. Re-run it — a failed check must not be skipped.',
      })
      return
    }
    if (!data.ok) {
      onValidityChange({
        canAdvance: false,
        blockingReason: data.error ?? 'Preflight was blocked.',
      })
      return
    }
    if (data.workloads.some(workloadHasBlockingError)) {
      onValidityChange({
        canAdvance: false,
        blockingReason: 'Resolve the blocking prerequisites (red), then re-run preflight.',
      })
      return
    }
    onValidityChange({ canAdvance: true })
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [
    provider,
    data,
    preflightQuery.isLoading,
    preflightQuery.isFetching,
    preflightQuery.isError,
  ])

  if (provider === null) {
    return (
      <Alert severity="info">
        Pick a provider first — then Reeve will run the prerequisite checks for it here.
      </Alert>
    )
  }

  const rerun = () => {
    void preflightQuery.refetch()
  }

  return (
    <Box>
      <Stack direction="row" sx={{ alignItems: 'center', justifyContent: 'space-between', mb: 2 }}>
        <Typography variant="body2" color="textSecondary" sx={{ pr: 2 }}>
          Reeve checked what this plugin needs before it can run. Fix any blocking items (red) below,
          then re-run — the first install trades one values.yaml edit for a guided checklist.
        </Typography>
        <Button
          variant="outlined"
          size="small"
          startIcon={preflightQuery.isFetching ? <CircularProgress size={14} /> : <RefreshIcon />}
          disabled={preflightQuery.isFetching}
          onClick={rerun}
          sx={{ flexShrink: 0 }}
        >
          Re-run preflight
        </Button>
      </Stack>

      <Alert severity="info" sx={{ mb: 2 }} data-testid="preflight-parameters-note">
        {parametersStepPrecedes
          ? 'These checks reflect the parameters you entered. Change a parameter (Back) or re-run to re-check the cluster — any device path, node selector or storage class you set is included here.'
          : 'These checks reflect this deployment’s current parameters. Re-run to re-check the cluster — any device path, node selector or storage class already set is included here.'}
      </Alert>

      {preflightQuery.isLoading && (
        <Stack sx={{ alignItems: 'center', py: 4 }}>
          <CircularProgress />
          <Typography variant="body2" sx={{ mt: 1 }}>
            Running preflight checks…
          </Typography>
        </Stack>
      )}

      {preflightQuery.isError && (
        <Alert severity="error">
          Preflight could not run. This step blocks until it succeeds — re-run it above once the
          backend or provider is reachable again.
        </Alert>
      )}

      {!preflightQuery.isLoading && !preflightQuery.isError && data && (
        <PreflightChecklist data={data} onRerun={rerun} rerunning={preflightQuery.isFetching} />
      )}
    </Box>
  )
}
