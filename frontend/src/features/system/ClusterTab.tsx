import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import {
  Alert, AlertTitle, Box, Button, Chip, Dialog, DialogActions, DialogContent, DialogContentText, DialogTitle, Paper, Skeleton, Stack, Typography,
} from '@mui/material'
import type { Alert as AlertDto } from '../../contracts/alertContracts'
import { RecoveryErrorCodes } from '../../contracts/recoveryContracts'
import type { RecoveryStatusResponse, SystemStatusReplica } from '../../contracts/generated/ops'
import { apiClient } from '../../lib/api'
import { ApiError } from '../../lib/http'
import { queryKeys } from '../../lib/queryKeys'
import { CapabilitySwitchedOffNotice, CAPABILITY_SWITCHED_OFF_TITLE } from '../../components/CapabilitySwitchedOffNotice'
import { useAuthStore, useIsCapabilityOn } from '../auth/authStore'
import { alertsOfReplica, unclaimedByReplicas } from './alertClaims'
import { AlertRows, AlertsLink } from './AlertRows'
import { BackgroundWorkBox } from './BackgroundWorkBox'
import { ClusterLogs } from './ClusterLogs'
import { LoadFailure } from './LoadFailure'
import { NativeAlertMarks } from './NativeAlertMarks'
import { inSafeMode, noStatusReport, replicaFailure, replicaRefusal } from './replicaFacts'
import { SafeModePlugins } from './SafeModePlugins'
import { useAreaAlerts } from './useBoxAlerts'
import { useSystemStatus } from './useSystemStatus'

const EMPTY_PERMISSIONS: readonly string[] = []

type Pending = { kind: 'restart' | 'remove'; replicaId: string; safeMode: boolean; failing: boolean }

const isRunning = (replica: SystemStatusReplica) => replica.bootState === 'Running'

function StateChip({ replica, nextBootSafeMode }: { replica: SystemStatusReplica; nextBootSafeMode: boolean }) {
  if (replica.safeMode) return <Chip size="small" color="error" label="Safe mode" />
  if (nextBootSafeMode) return <Chip size="small" color="warning" label="Safe mode on next boot" />
  const color = replica.bootState === 'Failed' ? 'error' : replica.bootState === 'Refused' ? 'warning' : replica.bootState === 'Running' ? 'success' : 'default'
  return <Chip size="small" variant="outlined" color={color} label={replica.bootState} />
}

interface ReplicaItemProps {
  replica: SystemStatusReplica
  alerts: readonly AlertDto[]
  threshold: number
  nextBootSafeMode: boolean
  busy: boolean
  restartAllowed: boolean
  onAct: (pending: Pending) => void
}

function ReplicaItem({ replica, alerts, threshold, nextBootSafeMode, busy, restartAllowed, onAct }: ReplicaItemProps) {
  const safeMode = replica.safeMode === true
  const failure = replicaFailure(replica, threshold)
  const refusal = replicaRefusal(replica)
  const noReport = noStatusReport(replica)
  return (
    <Stack
      component="li"
      data-testid={`replica-${replica.replicaId}`}
      sx={{ gap: 1, p: { xs: 1.5, sm: 2 }, borderTop: 1, borderColor: 'divider', '&:first-of-type': { borderTop: 0 } }}
    >
      <Stack direction="row" sx={{ alignItems: 'center', flexWrap: 'wrap', columnGap: 1.25, rowGap: 0.5 }}>
        <Typography variant="body2" sx={{ fontWeight: 600, overflowWrap: 'anywhere' }}>{replica.replicaId}</Typography>
        <StateChip replica={replica} nextBootSafeMode={nextBootSafeMode} />
        <NativeAlertMarks alerts={alertsOfReplica(alerts, replica)} boxId="cluster" />
        {replica.buildVersion ? <Typography variant="body2" color="textSecondary">build {replica.buildVersion}</Typography> : null}
      </Stack>
      {safeMode && replica.safeModeReason ? (
        <Typography variant="body2" color="textSecondary" sx={{ overflowWrap: 'anywhere' }}>{replica.safeModeReason}</Typography>
      ) : null}
      {failure ? (
        <Typography variant="body2" color="textSecondary" sx={{ overflowWrap: 'anywhere' }} data-testid={`failure-${replica.replicaId}`}>
          {failure.headline}{failure.reason ? `: ${failure.reason}` : ''}
        </Typography>
      ) : null}
      {refusal ? (
        <Typography variant="body2" color="warningText" sx={{ overflowWrap: 'anywhere' }} data-testid={`refusal-${replica.replicaId}`}>{refusal}</Typography>
      ) : null}
      {noReport ? <Typography variant="body2" color="warningText">{noReport}</Typography> : null}
      {replica.heldUnitKinds?.length ? (
        <Typography variant="body2" color="textSecondary" sx={{ overflowWrap: 'anywhere' }} data-testid={`units-${replica.replicaId}`}>
          Runs {replica.heldUnitKinds.join(', ')}
        </Typography>
      ) : null}
      <Stack direction="row" sx={{ gap: 1, flexWrap: 'wrap' }}>
        {isRunning(replica) ? (
          <Button
            size="small"
            variant="outlined"
            color="warning"
            disabled={busy || !restartAllowed}
            title={restartAllowed ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
            onClick={() => onAct({ kind: 'restart', replicaId: replica.replicaId, safeMode, failing: false })}
          >
            {safeMode ? 'Exit safe mode and restart' : 'Restart'}
          </Button>
        ) : (
          <Button size="small" variant="outlined" disabled={busy} onClick={() => onAct({ kind: 'remove', replicaId: replica.replicaId, safeMode, failing: replica.consecutiveFailures > 0 })}>
            Remove from list
          </Button>
        )}
      </Stack>
    </Stack>
  )
}

function ConfirmDialog({ open, pending, busy, onCancel, onConfirm }: { open: boolean; pending: Pending | null; busy: boolean; onCancel: () => void; onConfirm: () => void }) {
  const restart = pending?.kind === 'restart'
  const title = restart ? (pending.safeMode ? 'Exit safe mode and restart?' : 'Restart replica?') : 'Remove replica from the list?'
  return (
    <Dialog open={open} onClose={onCancel} fullWidth maxWidth="xs">
      <DialogTitle>{title}</DialogTitle>
      <DialogContent>
        <DialogContentText data-testid="cluster-confirm-text">
          {restart ? (
            <>
              This shuts down replica <strong style={{ overflowWrap: 'anywhere' }}>{pending?.replicaId}</strong>{pending?.safeMode ? ' (it is in safe mode)' : ''} immediately and resets its
              failed-boot counter. The orchestrator relaunches it under its restart policy.
            </>
          ) : (
            <>
              This forgets the boot history of <strong style={{ overflowWrap: 'anywhere' }}>{pending?.replicaId}</strong>
              {pending?.failing ? ', including its count of failed boots, which resets to zero' : ''}. It does not stop anything; a replica that is running is refused.
            </>
          )}
        </DialogContentText>
      </DialogContent>
      <DialogActions>
        <Button onClick={onCancel}>Cancel</Button>
        <Button variant="contained" color={restart ? 'warning' : 'primary'} disabled={busy} onClick={onConfirm} data-testid="cluster-confirm-button">
          {restart ? (pending.safeMode ? 'Exit safe mode and restart' : 'Restart') : 'Remove from list'}
        </Button>
      </DialogActions>
    </Dialog>
  )
}

function ReplicasBox({ replicas, alerts, recovery }: { replicas: readonly SystemStatusReplica[]; alerts: readonly AlertDto[]; recovery: RecoveryStatusResponse | undefined }) {
  const queryClient = useQueryClient()
  const [pending, setPending] = useState<Pending | null>(null)
  const [open, setOpen] = useState(false)
  const [restarted, setRestarted] = useState<string | null>(null)
  const hostOperationsOn = useIsCapabilityOn('hostOperations')
  const refresh = () => { void queryClient.invalidateQueries({ queryKey: queryKeys.systemStatus }) }

  const restart = useMutation({
    mutationFn: (replicaId: string) => apiClient.recovery.requestRestart(replicaId),
    onSuccess: (response) => {
      setRestarted(response?.targetReplicaId ?? '')
      refresh()
    },
    onError: (error: unknown) => {
      const code = error instanceof ApiError ? error.errorCode : undefined
      if (code === RecoveryErrorCodes.ReplicaNotRunning || code === RecoveryErrorCodes.ReplicaNoAnswer) refresh()
    },
  })
  const remove = useMutation({
    mutationFn: (replicaId: string) => apiClient.system.removeReplica(replicaId),
    onSettled: refresh,
  })

  const busy = restart.isPending || remove.isPending
  const confirm = () => {
    if (!pending) return
    setOpen(false)
    restart.reset()
    remove.reset()
    setRestarted(null)
    if (pending.kind === 'restart') restart.mutate(pending.replicaId)
    else remove.mutate(pending.replicaId)
  }
  const failure = restart.error ?? remove.error
  const atThreshold = new Set((recovery?.replicas ?? []).filter((row) => row.atAutoEngageThreshold).map((row) => row.replicaId))

  return (
    <Paper variant="outlined" component="section" aria-labelledby="cluster-replicas-heading" sx={{ overflow: 'hidden' }}>
      <Typography id="cluster-replicas-heading" variant="subtitle1" component="h3" sx={{ fontWeight: 700, px: { xs: 1.5, sm: 2 }, pt: 1.5, pb: 1 }}>
        Replicas
      </Typography>
      {hostOperationsOn ? null : <CapabilitySwitchedOffNotice sx={{ mx: { xs: 1.5, sm: 2 }, mb: 1 }} />}
      {restarted !== null ? (
        <Alert severity="info" sx={{ mx: { xs: 1.5, sm: 2 }, mb: 1 }} data-testid="restart-acknowledged">
          <AlertTitle>Restart requested</AlertTitle>
          Replica <strong>{restarted}</strong> confirmed the request and is shutting down. Its orchestrator relaunches it.
        </Alert>
      ) : null}
      {failure ? (
        <Alert severity="error" sx={{ mx: { xs: 1.5, sm: 2 }, mb: 1 }} data-testid="cluster-action-error">{failure instanceof Error ? failure.message : 'The request failed.'}</Alert>
      ) : null}
      {replicas.length === 0 ? (
        <Typography color="textSecondary" sx={{ px: { xs: 1.5, sm: 2 }, pb: 2 }}>No replicas are known yet.</Typography>
      ) : (
        <Box component="ul" aria-label="Replicas" sx={{ listStyle: 'none', m: 0, p: 0, borderTop: 1, borderColor: 'divider' }}>
          {replicas.map((replica) => (
            <ReplicaItem
              key={replica.replicaId}
              replica={replica}
              alerts={alerts}
              threshold={recovery?.autoEngageThreshold ?? 0}
              nextBootSafeMode={atThreshold.has(replica.replicaId) && replica.safeMode !== true}
              busy={busy}
              restartAllowed={hostOperationsOn}
              onAct={(next) => { setPending(next); setOpen(true) }}
            />
          ))}
        </Box>
      )}
      <ConfirmDialog open={open} pending={pending} busy={busy} onCancel={() => setOpen(false)} onConfirm={confirm} />
    </Paper>
  )
}

function ClusterAlerts({ alerts, replicas, failure, onRetry }: { alerts: readonly AlertDto[]; replicas: readonly SystemStatusReplica[]; failure: Error | null; onRetry: () => void }) {
  if (failure) return <LoadFailure what="The alerts" error={failure} onRetry={onRetry} />
  const unclaimed = unclaimedByReplicas(alerts, replicas)
  if (unclaimed.length === 0) return null
  return (
    <Paper variant="outlined" component="section" aria-labelledby="cluster-alerts-heading" sx={{ p: { xs: 1.5, sm: 2 } }}>
      <Typography id="cluster-alerts-heading" variant="subtitle1" component="h3" sx={{ fontWeight: 700, pb: 1 }}>Alerts</Typography>
      <Stack spacing={1}>
        <AlertRows alerts={unclaimed} />
        <AlertsLink boxId="cluster" />
      </Stack>
    </Paper>
  )
}

function Loading() {
  return (
    <Paper variant="outlined" sx={{ p: 2.5 }} aria-busy="true" data-testid="cluster-loading">
      {[0, 1, 2].map((row) => <Skeleton key={row} variant="text" height={36} />)}
    </Paper>
  )
}

export function ClusterTab() {
  const permissions = useAuthStore((state) => state.user?.permissions ?? EMPTY_PERMISSIONS)
  const status = useSystemStatus()
  const recovery = useQuery({
    queryKey: queryKeys.recovery.status,
    queryFn: ({ signal }) => apiClient.recovery.getStatus(signal),
    enabled: permissions.includes('home.manage'),
    retry: false,
  })
  const box = status.data?.boxes.find((candidate) => candidate.id === 'cluster')
  const alerts = useAreaAlerts('Cluster', permissions.includes('home.manage'))
  const detail = box?.detail && 'replicas' in box.detail ? box.detail : null

  if (!permissions.includes('home.manage')) {
    return <Alert severity="info" data-testid="cluster-denied">Cluster details need the permission to manage the home.</Alert>
  }
  const alertsCard = <ClusterAlerts alerts={alerts.data?.items ?? []} replicas={detail?.replicas ?? []} failure={alerts.error} onRetry={() => void alerts.refetch()} />
  if (status.error) {
    return (
      <Stack spacing={2.5}>
        {alertsCard}
        <Alert severity="error" action={<Button color="inherit" size="small" onClick={() => void status.refetch()}>Retry</Button>}>
          The cluster state could not be loaded: {status.error.message}
        </Alert>
      </Stack>
    )
  }
  if (status.isLoading || !status.data) return <Loading />
  if (!box) return <Alert severity="info" data-testid="cluster-denied">Your account cannot see the cluster.</Alert>
  if (!detail) {
    return (
      <Stack spacing={2.5}>
        {alertsCard}
        <Alert severity="error" action={<Button color="inherit" size="small" onClick={() => void status.refetch()}>Retry</Button>}>
          {box.fact}
        </Alert>
      </Stack>
    )
  }

  const safeModeActive = detail.replicas.some((replica) => replica.safeMode === true) || inSafeMode(recovery.data)
  return (
    <Stack spacing={2.5}>
      {alertsCard}
      <ReplicasBox replicas={detail.replicas} alerts={alerts.data?.items ?? []} recovery={recovery.data} />
      <BackgroundWorkBox />
      <ClusterLogs replicas={detail.replicas.filter(isRunning)} />
      {safeModeActive ? <SafeModePlugins /> : null}
    </Stack>
  )
}
